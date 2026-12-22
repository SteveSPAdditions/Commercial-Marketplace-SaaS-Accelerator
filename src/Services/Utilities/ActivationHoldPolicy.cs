namespace Marketplace.SaaS.Accelerator.Services.Utilities;

/// <summary>Why a subscription is held for manual publisher activation instead of self-service activation.</summary>
public enum ActivationHoldKind
{
    /// <summary>No hold: the subscription may self-service activate.</summary>
    None,

    /// <summary>The purchaser tenant already runs Read and Understood under ZoHo billing (see <see cref="ZoHoTenantGuard"/>).</summary>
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
    /// Evaluates the hold for a subscription that is waiting to be activated.
    /// </summary>
    /// <param name="existingZoHoCustomer">The purchaser tenant was detected as an existing ZoHo-billed Read and Understood customer.</param>
    /// <param name="isPublicPlan">The plan is on the PublicPlanIds allowlist.</param>
    /// <param name="planId">The Marketplace plan id (for the publisher wording).</param>
    /// <param name="isRepeatFreeTrial">The subscription is a repeat free trial.</param>
    public static ActivationHold Evaluate(bool existingZoHoCustomer, bool isPublicPlan, string planId, bool isRepeatFreeTrial)
    {
        if (existingZoHoCustomer)
        {
            return ActivationHold.Create(
                ActivationHoldKind.ExistingZoHoCustomer,
                "Existing ZoHo customer",
                "This tenant already runs Read and Understood under ZoHo billing. Do NOT activate until the "
                    + "ZoHo -> Marketplace migration pre-checks are done: agree the site inventory and the residual ZoHo "
                    + "credit with the customer, and for enterprise-private set TenantRegions.MeteredUserThreshold in every "
                    + "regional master. After activation, cancel ALL of the customer's ZoHo subscriptions as soon as TenantRegions "
                    + "shows MarketplaceSaaS for the tenant (the daily region reconcile, the day after Setup saves the region), "
                    + "not before: until then the tenant still runs as ZoHo. "
                    + "Runbook: Marketplace-Migration-ZoHo-PrivateOffer-Runbook.md.",
                "Your organisation already uses Read and Understood under a direct (non-Marketplace) subscription. "
                    + "So that you are not billed twice, the publisher will contact you to agree the move (which sites to carry "
                    + "over, and any remaining value on your existing subscription) before activating this Marketplace subscription. "
                    + "The publisher has been notified.");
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
}
