// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for license information.

using System;
using System.Collections.Generic;

namespace Marketplace.SaaS.Accelerator.Services.Models;

/// <summary>
/// Subscription Result Extension.
/// </summary>
/// <seealso cref="Microsoft.Marketplace.SaasKit.Models.SubscriptionResult" />
public class SubscriptionResultExtension : SubscriptionResult
{
    /// <summary>
    /// Gets or sets a value indicating whether this instance is metering supported.
    /// </summary>
    /// <value>
    ///   <c>true</c> if this instance is metering supported; otherwise, <c>false</c>.
    /// </value>
    public bool IsMeteringSupported { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this instance is per user plan.
    /// </summary>
    /// <value>
    ///   <c>true</c> if this instance is per user plan; otherwise, <c>false</c>.
    /// </value>
    public bool IsPerUserPlan { get; set; }

    /// <summary>
    /// Gets or sets the unique identifier plan identifier.
    /// </summary>
    /// <value>
    /// The unique identifier plan identifier.
    /// </value>
    public Guid GuidPlanId { get; set; }

    /// <summary>
    /// Gets or sets the subscription parameters.
    /// </summary>
    /// <value>
    /// The subscription parameters.
    /// </value>
    public List<SubscriptionParametersModel> SubscriptionParameters { get; set; }

    /// <summary>
    /// Gets or sets the name of the event.
    /// </summary>
    /// <value>
    /// The name of the event.
    /// </value>
    public string EventName { get; set; }

    /// <summary>
    /// Gets or sets the subscription status.
    /// </summary>
    /// <value>
    /// The subscription status.
    /// </value>
    public SubscriptionStatusEnumExtension SubscriptionStatus { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this instance is automatic provisioning supported.
    /// </summary>
    /// <value>
    ///   <c>true</c> if this instance is automatic provisioning supported; otherwise, <c>false</c>.
    /// </value>
    public bool IsAutomaticProvisioningSupported { get; set; }
       
        
    /// <summary>
    /// Gets or sets a value indicating if we allow subscription updates on the customer side.
    /// </summary>
    public bool AcceptSubscriptionUpdates { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this subscription's plan is a private-offer plan
    /// (not on the configured public-plan allowlist) and therefore requires the metered user
    /// threshold (N) to be captured before manual activation.
    /// </summary>
    public bool IsMeteredThresholdRequired { get; set; }

    /// <summary>
    /// Gets or sets the metered user threshold (N) currently stored for this subscription
    /// (SubscriptionTenantConsent), if any. Null for public plans and uncaptured rows.
    /// </summary>
    public int? MeteredUserThreshold { get; set; }

    /// <summary>
    /// When the purchaser tenant was found to have, or have had, a ZoHo plan (Subscriptions.ZoHoMigrationDetectedUtc).
    /// AdminSite shows the ZoHo migration notice beside the Activate button while this is set and the
    /// purchase is not active.
    /// </summary>
    public DateTime? ZoHoMigrationDetectedUtc { get; set; }

    /// <summary>The publisher-only ZoHo hold reason, for that notice.</summary>
    public string ZoHoPublisherReason { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the customer-portal terms gate is switched on
    /// (ApplicationConfiguration TermsAcceptanceRequired).
    /// </summary>
    public bool TermsAcceptanceRequired { get; set; }

    /// <summary>
    /// Gets or sets the recorded acceptance of the Microsoft Standard Contract + publisher
    /// amendment for this subscription (SubscriptionTermsAcceptance), or null if not yet accepted.
    /// </summary>
    public DataAccess.Entities.SubscriptionTermsAcceptance TermsAcceptance { get; set; }
}