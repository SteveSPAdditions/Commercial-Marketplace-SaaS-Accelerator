using System;
using Marketplace.SaaS.Accelerator.Services.Models;

namespace Marketplace.SaaS.Accelerator.Services.Utilities;

/// <summary>
/// Recognises a purchaser tenant that already runs Read and Understood under ZoHo (direct) billing,
/// from the Function1 region lookup.
///
/// Why it matters: activating a Marketplace subscription over a ZoHo tenant starts Microsoft
/// billing while the ZoHo subscriptions keep billing too, and the first Setup region step then
/// permanently switches the tenant's TenantRegions provider to MarketplaceSaaS. That move is the
/// operator-led ZoHo -> Marketplace migration (residual credit, per-site conversion, ZoHo
/// cancellation), so such purchases are held for manual publisher activation.
///
/// The test needs BOTH signals. Function1 answers its default provider -- ZoHoBilling -- when the
/// tenant has no TenantRegions row at all, so the provider alone would flag every brand-new
/// customer. A real (non-"?") region proves the row exists. Fallback / failed lookups never match:
/// detection fails OPEN (a lookup outage must not block every purchase).
/// </summary>
public static class ZoHoTenantGuard
{
    /// <summary>TenantRegions.SubscriptionProvider value for ZoHo-billed tenants.</summary>
    public const string ZoHoBillingProvider = "ZoHoBilling";

    /// <summary>
    /// True when the lookup positively identifies an existing tenant whose provider is ZoHo billing.
    /// </summary>
    /// <param name="lookup">The Function1 region lookup for the purchaser tenant.</param>
    public static bool IsExistingZoHoCustomer(TenantRegionInfo lookup)
    {
        if (lookup == null || lookup.IsFallback)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(lookup.AzRegion) || lookup.AzRegion == "?")
        {
            return false;
        }

        return string.Equals(lookup.SubscriptionProvider?.Trim(), ZoHoBillingProvider, StringComparison.OrdinalIgnoreCase);
    }
}
