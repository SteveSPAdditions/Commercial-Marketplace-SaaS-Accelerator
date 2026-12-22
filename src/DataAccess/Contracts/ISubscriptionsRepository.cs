using System;
using System.Collections.Generic;
using Marketplace.SaaS.Accelerator.DataAccess.Entities;

namespace Marketplace.SaaS.Accelerator.DataAccess.Contracts;

/// <summary>
/// SubscriptionsRepository Interface.
/// </summary>
/// <seealso cref="Microsoft.Marketplace.SaasKit.Client.DataAccess.Contracts.IBaseRepository{Microsoft.Marketplace.SaasKit.Client.DataAccess.Entities.Subscriptions}" />
/// <seealso cref="System.IDisposable" />
/// <seealso cref="Microsoft.Marketplace.SaasKit.DataAccess.Contracts.IBaseRepository{Microsoft.Marketplace.SaasKit.DataAccess.Entities.Subscriptions}" />
public interface ISubscriptionsRepository : IDisposable, IBaseRepository<Subscriptions>
{
    /// <summary>
    /// Gets the subscriptions by email address.
    /// </summary>
    /// <param name="partnerEmailAddress">The partner email address.</param>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <param name="isIncludeDeactvated">if set to <c>true</c> [is include deactvated].</param>
    /// <returns> Subscriptions.</returns>
    IEnumerable<Subscriptions> GetSubscriptionsByEmailAddress(string partnerEmailAddress, Guid subscriptionId, bool isIncludeDeactvated = false);

    /// <summary>
    /// Gets the subscriptions by schedule identifier.
    /// </summary>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <param name="isIncludeDeactvated">if set to <c>true</c> [is include deactvated].</param>
    /// <returns> Subscriptions.</returns>
    Subscriptions GetById(Guid subscriptionId, bool isIncludeDeactvated = false);

    /// <summary>
    /// Gets all subscriptions (any status, including unsubscribed) belonging to the same
    /// purchaser, matched by tenant id or, when the tenant is unknown, by purchaser email.
    /// Used for free-trial history checks.
    /// </summary>
    /// <param name="purchaserTenantId">The purchaser tenant identifier (may be null).</param>
    /// <param name="purchaserEmail">The purchaser email address (fallback match).</param>
    /// <param name="excludeAmpSubscriptionId">A subscription to exclude (the one being evaluated).</param>
    /// <returns>Prior subscriptions for the purchaser.</returns>
    IEnumerable<Subscriptions> GetByPurchaser(Guid? purchaserTenantId, string purchaserEmail, Guid excludeAmpSubscriptionId);

    /// <summary>
    /// Updates the status for subscription.
    /// </summary>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <param name="subscriptionStatus">The subscription status.</param>
    /// <param name="isActive">if set to <c>true</c> [is active].</param>
    void UpdateStatusForSubscription(Guid subscriptionId, string subscriptionStatus, bool isActive);

    /// <summary>
    /// Updates the plan for subscription.
    /// </summary>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <param name="planId">The plan identifier.</param>
    void UpdatePlanForSubscription(Guid subscriptionId, string planId);

    /// <summary>
    /// Updates the quantity for subscription.
    /// </summary>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <param name="quantity">The quantity identifier.</param>
    void UpdateQuantityForSubscription(Guid subscriptionId, int quantity);

    /// <summary>
    /// Updates the term (unit + start/end dates) for subscription. Term moves on activation,
    /// plan change and renewal; only these three columns are touched.
    /// </summary>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <param name="term">The term unit (e.g. P1M / P1Y).</param>
    /// <param name="startDate">The term start (UTC).</param>
    /// <param name="endDate">The term end (UTC).</param>
    void UpdateTermForSubscription(Guid subscriptionId, string term, DateTime? startDate, DateTime? endDate);

    /// <summary>
    /// Records that the subscription's purchaser tenant is an existing ZoHo-billed customer. Set-once:
    /// a row that already carries a detection time keeps it. Only that column (and ModifyDate) is written.
    /// </summary>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <param name="detectedUtc">When the detection happened (UTC).</param>
    /// <returns><c>true</c> when the flag was newly set; <c>false</c> when already set or the subscription is unknown.</returns>
    bool MarkZoHoMigrationDetected(Guid subscriptionId, DateTime detectedUtc);

    /// <summary>
    /// Gets the subscriptions parameters by identifier.
    /// </summary>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <param name="planId">The plan identifier.</param>
    /// <returns>List of parameters related to the subscription.</returns>
    List<SubscriptionParametersOutput> GetSubscriptionsParametersById(Guid subscriptionId, Guid planId);

    /// <summary>
    /// Adds the subscription parameters.
    /// </summary>
    /// <param name="subscriptionParametersOutput">The subscription parameters output.</param>
    void AddSubscriptionParameters(SubscriptionParametersOutput subscriptionParametersOutput);
}