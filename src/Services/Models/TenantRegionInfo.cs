// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for license information.

using System.Collections.Generic;

namespace Marketplace.SaaS.Accelerator.Services.Models;

/// <summary>
/// Response shape from the Read and Understood AzRSvc Function1 service.
/// Mirrors the existing TenantRegionReqResponse in the Legeris codebase.
/// </summary>
public class TenantRegionInfo
{
    /// <summary>The tenant's existing Azure region, or "?" if unknown.</summary>
    public string AzRegion { get; set; }

    /// <summary>Publisher-maintained list of selectable regions.</summary>
    public List<RegionSelector> AzureRegionSelectors { get; set; } = new();

    /// <summary>Non-null when Function1 returned an error or fallback was used.</summary>
    public string Error { get; set; }

    /// <summary>True when this result came from the configured fallback list, not Function1.</summary>
    public bool IsFallback { get; set; }

    /// <summary>
    /// The tenant's Read and Understood billing provider as Function1 reports it ("ZoHoBilling" or
    /// "MarketplaceSaaS"). Only meaningful when <see cref="AzRegion"/> identifies the tenant:
    /// Function1 answers its DEFAULT provider (ZoHoBilling) when the tenant has no TenantRegions
    /// row, so on its own this does not mean the tenant is a ZoHo customer. See ZoHoTenantGuard.
    /// </summary>
    public string SubscriptionProvider { get; set; }

    /// <summary>
    /// Function1's explicit ZoHo answer (sent CheckZoHoPlans): true when the tenant has, or has had, a
    /// ZoHo plan -- with or without a region; false when the checks ran and found none (including no
    /// TenantRegions row); null when a check could not run (<see cref="ZoHoCheckError"/> says why) or an
    /// older Function1 did not answer. See ZoHoTenantGuard.
    /// </summary>
    public bool? HasZoHoPlan { get; set; }

    /// <summary>Why <see cref="HasZoHoPlan"/> is null, when a check could not run; otherwise null.</summary>
    public string ZoHoCheckError { get; set; }
}

/// <summary>A single region selector entry: {key, text}.</summary>
public class RegionSelector
{
    public string Key { get; set; }
    public string Text { get; set; }
}
