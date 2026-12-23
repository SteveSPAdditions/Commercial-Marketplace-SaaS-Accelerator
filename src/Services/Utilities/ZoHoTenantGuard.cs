using System;
using System.Collections.Generic;
using Marketplace.SaaS.Accelerator.Services.Models;

namespace Marketplace.SaaS.Accelerator.Services.Utilities;

/// <summary>
/// Recognises a purchaser tenant that has, or has had, Read and Understood under ZoHo (direct)
/// billing, from the Function1 region lookup. Any ZoHo plan, whatever its status (live, trial,
/// cancelled or expired), holds the Marketplace activation for the publisher.
///
/// Why it matters: activating a Marketplace subscription over a ZoHo tenant starts Microsoft
/// billing while the ZoHo subscriptions may keep billing too, and Read and Understood then switches
/// the tenant's TenantRegions provider to MarketplaceSaaS. That move is the operator-led
/// ZoHo -> Marketplace migration (residual credit, per-site conversion, ZoHo cancellation), so such
/// purchases are held for manual publisher activation.
///
/// Function1 (sent CheckZoHoPlans) answers <see cref="TenantRegionInfo.HasZoHoPlan"/> explicitly:
/// true for a ZoHo row with or without a region, or a MarketplaceSaaS tenant with a site still on a
/// ZoHo plan that is not cancelled or deleted; false when the checks ran and found neither.
///
/// When that answer is missing -- an older Function1, or null because a check could not run -- the
/// old rule applies and needs BOTH signals: Function1 answers its default provider (ZoHoBilling)
/// when the tenant has no TenantRegions row at all, so the provider alone would flag every
/// brand-new customer, and a real (non-"?") region proves the row exists. Fallback / failed lookups
/// never match: detection fails OPEN (a lookup outage must not block every purchase; see the open
/// decision in ZoHo-Hold-Corrections-Brief.md).
/// </summary>
public static class ZoHoTenantGuard
{
    /// <summary>TenantRegions.SubscriptionProvider value for ZoHo-billed tenants.</summary>
    public const string ZoHoBillingProvider = "ZoHoBilling";

    /// <summary>
    /// True when the lookup identifies a tenant that has, or has had, a ZoHo plan.
    /// </summary>
    /// <param name="lookup">The Function1 region lookup for the purchaser tenant.</param>
    public static bool IsExistingZoHoCustomer(TenantRegionInfo lookup)
    {
        if (lookup == null)
        {
            return false;
        }

        // The explicit answer wins, even when the region is "?" (very old ZoHo rows have none).
        if (lookup.HasZoHoPlan.HasValue)
        {
            return lookup.HasZoHoPlan.Value;
        }

        // No answer: an older Function1, or a check that could not run. Today's rule.
        if (lookup.IsFallback)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(lookup.AzRegion) || lookup.AzRegion == "?")
        {
            return false;
        }

        return string.Equals(lookup.SubscriptionProvider?.Trim(), ZoHoBillingProvider, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// For a tenant the lookup flags as ZoHo: true when its TenantRegions row already shows
    /// MarketplaceSaaS (a migrated tenant with a site still on a ZoHo plan, so there is no switch to
    /// wait for), false when it still shows ZoHo billing, null when the lookup cannot say.
    /// </summary>
    /// <param name="lookup">The Function1 region lookup for the purchaser tenant.</param>
    public static bool? IsAlreadyMarketplace(TenantRegionInfo lookup)
    {
        if (lookup == null || lookup.IsFallback)
        {
            return null;
        }

        // The provider is only the row's own when the row is known to exist: an explicit ZoHo answer
        // of true, or a real region. Otherwise Function1 answers its default provider.
        var rowKnown = lookup.HasZoHoPlan == true
            || (!string.IsNullOrWhiteSpace(lookup.AzRegion) && lookup.AzRegion != "?");
        if (!rowKnown || string.IsNullOrWhiteSpace(lookup.SubscriptionProvider))
        {
            return null;
        }

        return string.Equals(lookup.SubscriptionProvider.Trim(), MarketplaceSaaSProvider, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>TenantRegions.SubscriptionProvider value for Marketplace-billed tenants.</summary>
    public const string MarketplaceSaaSProvider = "MarketplaceSaaS";
}

/// <summary>
/// Combines the HasZoHoPlan answers from several regional Function1 responses into one.
/// true from any region wins; otherwise a region whose check could not run (null with a reason)
/// makes the result null -- one region's unknown never becomes false; otherwise false when at
/// least one region checked and found nothing; otherwise (no region answered at all, e.g. an older
/// Function1) null with no reason. A region that could not be reached at all is simply not added:
/// every reachable region reads its own copy of the same TenantRegions row.
/// </summary>
public sealed class ZoHoPlanAnswerAccumulator
{
    private readonly List<string> errors = new();
    private bool anyTrue;
    private bool anyFalse;

    /// <summary>Adds one region's answer.</summary>
    /// <param name="region">Region slug, for the combined reason.</param>
    /// <param name="hasZoHoPlan">That region's HasZoHoPlan.</param>
    /// <param name="zoHoCheckError">That region's ZoHoCheckError.</param>
    public void Add(string region, bool? hasZoHoPlan, string zoHoCheckError)
    {
        if (hasZoHoPlan == true)
        {
            this.anyTrue = true;
        }
        else if (hasZoHoPlan == false)
        {
            this.anyFalse = true;
        }
        else if (!string.IsNullOrWhiteSpace(zoHoCheckError))
        {
            this.errors.Add($"[{region}] {zoHoCheckError}");
        }
    }

    /// <summary>The combined answer.</summary>
    public bool? HasZoHoPlan => this.anyTrue ? true : this.errors.Count > 0 ? null : this.anyFalse ? false : null;

    /// <summary>Why the combined answer is null; null when there is an answer or no region gave a reason.</summary>
    public string ZoHoCheckError => this.HasZoHoPlan.HasValue || this.errors.Count == 0 ? null : string.Join("; ", this.errors);

    /// <summary>
    /// The text to log as a Warning whenever the combined answer is null (the brief's interim rule:
    /// every null result is logged), including when no region answered the check at all; null when
    /// there is an answer.
    /// </summary>
    public string NullAnswerWarning => this.HasZoHoPlan.HasValue
        ? null
        : this.ZoHoCheckError
          ?? "no region answered the ZoHo plan check (every AzRegionSvc endpoint failed, or the AzRSvc release has no HasZoHoPlan)";
}
