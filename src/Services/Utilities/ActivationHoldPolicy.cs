namespace Marketplace.SaaS.Accelerator.Services.Utilities;

/// <summary>Why a subscription is held for manual publisher activation instead of self-service activation.</summary>
public enum ActivationHoldKind
{
    /// <summary>No hold: the subscription may self-service activate.</summary>
    None,

    /// <summary>The purchaser tenant has, or has had, Read and Understood under ZoHo billing (see <see cref="ZoHoTenantGuard"/>).</summary>
    ExistingZoHoCustomer,

    /// <summary>A private-offer plan (not on the PublicPlanIds allowlist): the metered user threshold is captured at manual activation.</summary>
    PrivatePlan,

    /// <summary>A repeat free trial (see <see cref="FreeTrialGuard"/>).</summary>
    RepeatFreeTrial,
}

/// <summary>
/// The outcome of <see cref="ActivationHoldPolicy.Evaluate"/>: whether activation is held, and the
/// wording for the publisher's pending-activation email and for the customer.
/// </summary>
public sealed class ActivationHold
{
    /// <summary>The "not held" result.</summary>
    public static readonly ActivationHold None = new ActivationHold(ActivationHoldKind.None, null, null, null);

    private ActivationHold(ActivationHoldKind kind, string publisherSubjectTag, string publisherReason, string customerMessage)
    {
        this.Kind = kind;
        this.PublisherSubjectTag = publisherSubjectTag;
        this.PublisherReason = publisherReason;
        this.CustomerMessage = customerMessage;
    }

    /// <summary>Why the subscription is held.</summary>
    public ActivationHoldKind Kind { get; }

    /// <summary>True when self-service activation must not happen.</summary>
    public bool IsHeld => this.Kind != ActivationHoldKind.None;

    /// <summary>Short tag appended to the publisher email subject, e.g. "Existing ZoHo customer".</summary>
    public string PublisherSubjectTag { get; }

    /// <summary>Plain-text explanation for the PUBLISHER only (internal instructions -- never shown to the customer).</summary>
    public string PublisherReason { get; }

    /// <summary>Plain-text message for the customer on the subscriptions page.</summary>
    public string CustomerMessage { get; }

    internal static ActivationHold Create(ActivationHoldKind kind, string publisherSubjectTag, string publisherReason, string customerMessage)
        => new ActivationHold(kind, publisherSubjectTag, publisherReason, customerMessage);
}

/// <summary>
/// Single decision point for "may this subscription self-service activate?", shared by the
/// portal-entry auto-activation and the customer's Activate button so the two can never disagree.
/// Precedence: existing ZoHo customer, then private plan, then repeat free trial -- the ZoHo case
/// carries the instructions that matter most and also covers a ZoHo customer on a private plan or trial.
/// </summary>
public static class ActivationHoldPolicy
{
    /// <summary>Customer wording for an ordinary manual-approval hold (private plan / repeat trial).</summary>
    public const string GenericCustomerMessage =
        "Your subscription requires publisher approval before it can be activated. The publisher has been notified and will activate it shortly.";

    /// <summary>
    /// Customer wording for an existing (or former) ZoHo customer. Right for customers whose ZoHo
    /// plans have ended too, so it makes no "billed twice" claim, and never names the internal reason.
    /// </summary>
    public const string ZoHoCustomerMessage =
        "Your organisation already has, or has previously had, Read and Understood under a direct (non-Marketplace) subscription. "
        + "The publisher will contact you to agree the move before activating this Marketplace subscription. The publisher has been notified.";

    /// <summary>The free-trial plan id.</summary>
    public const string FreeTrialPlanId = "free-trial";

    /// <summary>Microsoft's SaaS fulfillment life cycle, which voids a purchase not activated within 30 days.</summary>
    public const string FulfillmentLifeCycleUrl = "https://learn.microsoft.com/en-us/partner-center/marketplace-offers/pc-saas-fulfillment-life-cycle";

    /// <summary>
    /// Publisher-only guidance shared by the hold email, the late-detection email and AdminSite: the
    /// 30-day limit, the free-trial trap, when to cancel ZoHo, and checking converted sites first.
    /// </summary>
    /// <param name="planId">The Marketplace plan id.</param>
    /// <param name="tenantAlreadyMarketplace">
    /// True when TenantRegions already shows MarketplaceSaaS (a migrated tenant with a site still on a
    /// ZoHo plan), false when it still shows ZoHo, null when not known.
    /// </param>
    /// <param name="includeActivationAdvice">False once the subscription is active (no 30-day or trial-activation advice).</param>
    public static string ZoHoPublisherGuidance(string planId, bool? tenantAlreadyMarketplace, bool includeActivationAdvice = true)
    {
        var parts = new System.Collections.Generic.List<string>();

        if (includeActivationAdvice)
        {
            parts.Add("Microsoft voids a purchase that is not activated within 30 days, so agree the move and activate it within that time "
                + "(" + FulfillmentLifeCycleUrl + ").");

            if (string.Equals(planId?.Trim(), FreeTrialPlanId, System.StringComparison.OrdinalIgnoreCase))
            {
                parts.Add("This purchase is the free-trial plan: activating it turns a paying customer's converted sites into trials that expire. "
                    + "Ask the customer to buy a paid plan instead unless a trial is really intended.");
            }
        }

        var switchAdvice = tenantAlreadyMarketplace switch
        {
            true => "TenantRegions already shows MarketplaceSaaS for this tenant (it migrated earlier and a site is still on a ZoHo plan), "
                + "so there is no switch to wait for.",
            false => "Cancel the customer's ZoHo subscriptions only after TenantRegions shows MarketplaceSaaS for the tenant "
                + "(the daily region reconcile, the day after Setup saves the region), not before: until then the tenant still runs as ZoHo.",
            _ => "Cancel the customer's ZoHo subscriptions only after TenantRegions shows MarketplaceSaaS for the tenant "
                + "(the daily region reconcile, the day after Setup saves the region). If it already shows MarketplaceSaaS (an earlier "
                + "migration with a site still on a ZoHo plan), there is no switch to wait for.",
        };
        parts.Add(switchAdvice);

        parts.Add("Before cancelling any ZoHo plan, check which sites have converted: a site that has not been opened since the switch "
            + "stops working when its ZoHo plan is cancelled.");

        return string.Join(" ", parts);
    }

    /// <summary>
    /// Evaluates the hold for a subscription that is waiting to be activated.
    /// </summary>
    /// <param name="existingZoHoCustomer">The purchaser tenant was detected as an existing ZoHo-billed Read and Understood customer.</param>
    /// <param name="isPublicPlan">The plan is on the PublicPlanIds allowlist.</param>
    /// <param name="planId">The Marketplace plan id (for the publisher wording).</param>
    /// <param name="isRepeatFreeTrial">The subscription is a repeat free trial.</param>
    /// <param name="zoHoTenantAlreadyMarketplace">For a ZoHo hold: whether TenantRegions already shows MarketplaceSaaS (null = not known).</param>
    public static ActivationHold Evaluate(bool existingZoHoCustomer, bool isPublicPlan, string planId, bool isRepeatFreeTrial, bool? zoHoTenantAlreadyMarketplace = null)
    {
        if (existingZoHoCustomer)
        {
            return ActivationHold.Create(
                ActivationHoldKind.ExistingZoHoCustomer,
                "Existing ZoHo customer",
                ZoHoPublisherReason(planId, zoHoTenantAlreadyMarketplace),
                ZoHoCustomerMessage);
        }

        if (!isPublicPlan)
        {
            return ActivationHold.Create(
                ActivationHoldKind.PrivatePlan,
                "Private plan",
                $"Private plan '{planId}': capture the metered user threshold (N) and activate the subscription in the admin portal.",
                GenericCustomerMessage);
        }

        if (isRepeatFreeTrial)
        {
            return ActivationHold.Create(
                ActivationHoldKind.RepeatFreeTrial,
                "Repeat free trial",
                "Repeat free trial: a previous subscription from this purchaser was found. Activate only if you intend to grant another trial.",
                "Your free trial requires publisher approval because a previous subscription from your organization was found. "
                    + "The publisher has been notified and will activate it shortly.");
        }

        return ActivationHold.None;
    }

    /// <summary>The publisher reason for a ZoHo hold (also shown in AdminSite next to the Activate button).</summary>
    /// <param name="planId">The Marketplace plan id.</param>
    /// <param name="tenantAlreadyMarketplace">Whether TenantRegions already shows MarketplaceSaaS (null = not known).</param>
    public static string ZoHoPublisherReason(string planId, bool? tenantAlreadyMarketplace = null)
        => "This tenant has, or has had, Read and Understood under ZoHo billing (any ZoHo plan, live, trial, cancelled or expired, "
            + "holds activation). Do NOT activate until the ZoHo -> Marketplace migration pre-checks are done: agree the site inventory "
            + "and the residual ZoHo credit with the customer, and for enterprise-private set TenantRegions.MeteredUserThreshold in every "
            + "regional master. "
            + ZoHoPublisherGuidance(planId, tenantAlreadyMarketplace)
            + " Runbook: Marketplace-Migration-ZoHo-PrivateOffer-Runbook.md.";
}
