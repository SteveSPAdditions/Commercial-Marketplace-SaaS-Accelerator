// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for license information.

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Marketplace.SaaS.Accelerator.CustomerSite.Models;
using Marketplace.SaaS.Accelerator.DataAccess.Contracts;
using Marketplace.SaaS.Accelerator.Services.Configurations;
using Marketplace.SaaS.Accelerator.Services.Contracts;
using Marketplace.SaaS.Accelerator.Services.Helpers;
using Marketplace.SaaS.Accelerator.Services.Models;
using Marketplace.SaaS.Accelerator.Services.Services;
using Marketplace.SaaS.Accelerator.Services.Utilities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Identity.Web;

namespace Marketplace.SaaS.Accelerator.CustomerSite.Controllers;

/// <summary>
/// Persistent post-acceptance setup page for Read and Understood.
/// Steps: 1 subscription active (auto) - terms gate - 2 database region - 3 tenant consent - 4 sites
/// - 5 Teams activity consent. The terms gate (<see cref="ITermsAcceptanceService"/>) must be
/// satisfied before any other step can be actioned.
/// </summary>
public class SetupController : BaseController
{
    private readonly ISubscriptionsRepository subscriptionRepo;
    private readonly ISubscriptionTenantConsentRepository consentRepo;
    private readonly ISubscriptionSiteRepository siteRepo;
    private readonly IAzureRegionService regionService;
    private readonly ITenantAdminConsentService consentService;
    private readonly ISitePermissionService sitePermissionService;
    private readonly ITokenAcquisition tokenAcquisition;
    private readonly ITermsAcceptanceService termsService;
    private readonly SaaSApiClientConfiguration config;
    private readonly SaaSClientLogger<SetupController> logger;
    private readonly ApplicationLogService applicationLogService;
    private readonly IEmailService emailService;
    private readonly IApplicationConfigRepository applicationConfigRepository;
    private readonly IEmailTemplateRepository emailTemplateRepository;

    /// <summary>
    /// Graph scopes requested per-call during Setup. These are acquired just-in-time via
    /// incremental consent -- they do NOT need to be (and intentionally are not) consented at
    /// initial sign-in. When a token can't be acquired silently, the action throws
    /// MicrosoftIdentityWebChallengeUserException and the [AuthorizeForScopes]-decorated Resume
    /// action drives the interactive consent prompt at the point of use (Step 4).
    /// </summary>
    private static readonly string[] SitePermissionScopes = new[]
    {
        "https://graph.microsoft.com/Sites.FullControl.All",
    };

    public SetupController(
        IAppVersionService appVersionService,
        ISubscriptionsRepository subscriptionRepo,
        ISubscriptionTenantConsentRepository consentRepo,
        ISubscriptionSiteRepository siteRepo,
        IAzureRegionService regionService,
        ITenantAdminConsentService consentService,
        ISitePermissionService sitePermissionService,
        ITokenAcquisition tokenAcquisition,
        ITermsAcceptanceService termsService,
        SaaSApiClientConfiguration config,
        SaaSClientLogger<SetupController> logger,
        IApplicationLogRepository applicationLogRepository,
        IEmailService emailService,
        IApplicationConfigRepository applicationConfigRepository,
        IEmailTemplateRepository emailTemplateRepository) : base(appVersionService)
    {
        this.emailService = emailService;
        this.applicationConfigRepository = applicationConfigRepository;
        this.emailTemplateRepository = emailTemplateRepository;
        this.applicationLogService = new ApplicationLogService(applicationLogRepository);
        this.subscriptionRepo = subscriptionRepo;
        this.consentRepo = consentRepo;
        this.siteRepo = siteRepo;
        this.regionService = regionService;
        this.consentService = consentService;
        this.sitePermissionService = sitePermissionService;
        this.tokenAcquisition = tokenAcquisition;
        this.termsService = termsService;
        this.config = config;
        this.logger = logger;
    }

    /// <summary>
    /// Signed-in user's home tenant id (the 'tid' claim), or <see cref="Guid.Empty"/> if absent.
    /// </summary>
    private Guid CurrentUserTenantId
    {
        get
        {
            var tid = this.User?.FindFirst("http://schemas.microsoft.com/identity/claims/tenantid")?.Value
                ?? this.User?.FindFirst("tid")?.Value;
            return Guid.TryParse(tid, out var t) ? t : Guid.Empty;
        }
    }

    /// <summary>
    /// True for the statuses in which a subscription is still waiting for (manual) activation. Used
    /// with the existing-ZoHo-customer flag: such a tenant must not have its region saved or fanned
    /// out -- either one leads R&U to switch the tenant to Marketplace -- until the publisher has
    /// activated it after the migration pre-checks.
    /// </summary>
    /// <summary>Shown to an existing ZoHo customer whose region could not be confirmed.</summary>
    internal const string ExistingRegionUnconfirmedMessage =
        "Your organisation already has a Read and Understood region, which this subscription keeps, so it can't be chosen here. "
        + "We couldn't confirm it just now. Please reload this page in a few minutes; if this keeps happening, contact support.";

    private static bool IsAwaitingPublisherActivation(string subscriptionStatus)
        => subscriptionStatus == SubscriptionStatusEnumExtension.PendingFulfillmentStart.ToString()
           || subscriptionStatus == SubscriptionStatusEnumExtension.PendingActivation.ToString()
           || subscriptionStatus == SubscriptionStatusEnumExtension.ActivationFailed.ToString();

    /// <summary>Signed-in user's Entra object id (the 'oid' claim), or null if absent.</summary>
    private string CurrentUserObjectId =>
        this.User?.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")?.Value
        ?? this.User?.FindFirst("oid")?.Value;

    /// <summary>
    /// Terms gate for mutating Setup actions. Returns true (with a redirect-to-Index result carrying
    /// an error flash) when the subscription has not accepted the terms and the gate is switched on.
    /// Every action that changes Setup state calls this right after <see cref="TryAuthorizeSetup"/>,
    /// so the lock the checklist shows is enforced server-side, not just hidden in the UI.
    /// </summary>
    private bool TermsGateBlocks(Guid subscriptionId, out IActionResult blocked)
    {
        var terms = this.termsService.GetStatus(subscriptionId);
        if (terms.IsSatisfied)
        {
            blocked = null;
            return false;
        }

        this.TempData["FlashMessage"] = terms.IsMisconfigured
            ? "The terms documents have not been configured on this portal, so setup cannot continue yet. Please contact support."
            : "Please accept the terms before continuing with setup.";
        this.TempData["FlashIsError"] = true;
        blocked = this.RedirectToAction(nameof(Index), new { subscriptionId });
        return true;
    }

    /// <summary>
    /// Loads the subscription and authorizes the signed-in user against it. Access is granted to
    /// any user in the SAME TENANT as the subscription (<c>PurchaserTenantId</c>): the person who
    /// completes Setup (a tenant admin arriving from Azure -> SaaS) is frequently NOT the
    /// individual who purchased, so we authorize by tenant rather than by purchaser email.
    /// Returns false when the subscription is missing or belongs to a different tenant; the
    /// denial is logged. <paramref name="subscription"/> may be null on a false return.
    /// </summary>
    private bool TryAuthorizeSetup(Guid subscriptionId, out Marketplace.SaaS.Accelerator.DataAccess.Entities.Subscriptions subscription)
    {
        subscription = this.subscriptionRepo.GetById(subscriptionId);
        if (subscription == null)
        {
            this.logger.LogError(HttpUtility.HtmlEncode(
                $"Setup access denied: subscription {subscriptionId} not found (user {this.CurrentUserEmailAddress})"));
            return false;
        }

        var userTenantId = this.CurrentUserTenantId;
        if (userTenantId == Guid.Empty
            || subscription.PurchaserTenantId == null
            || subscription.PurchaserTenantId.Value != userTenantId)
        {
            this.logger.LogError(HttpUtility.HtmlEncode(
                $"Setup access denied for {subscriptionId}: user tenant '{userTenantId}' != subscription tenant '{subscription.PurchaserTenantId}' (user {this.CurrentUserEmailAddress})"));
            return false;
        }

        return true;
    }

    /// <summary>
    /// Standard response when the signed-in user is not authorized for a subscription's setup:
    /// surfaces a message on the subscriptions list (which reads TempData["ErrorMsg"]) and
    /// redirects there, rather than silently bouncing to the landing page.
    /// </summary>
    private IActionResult SetupAccessDenied()
    {
        this.TempData["ErrorMsg"] = "You don't have access to that subscription's setup. It must be completed by a user signed in to the same Microsoft Entra tenant as the subscription.";
        return this.RedirectToAction("Subscriptions", "Home");
    }

    [HttpGet("/Setup/{subscriptionId:guid}")]
    public async Task<IActionResult> Index(Guid subscriptionId, CancellationToken ct)
    {
        if (!this.User.Identity.IsAuthenticated)
        {
            return this.RedirectToAction("Index", "Home");
        }

        if (!this.TryAuthorizeSetup(subscriptionId, out var subscription))
        {
            return this.SetupAccessDenied();
        }

        var vm = await this.BuildSetupViewModelAsync(subscriptionId, subscription, ct).ConfigureAwait(false);

        if (this.TempData["FlashMessage"] is string flash)
        {
            vm.FlashMessage = flash;
            vm.FlashIsError = this.TempData["FlashIsError"] is bool b && b;
        }

        return this.View(vm);
    }

    /// <summary>
    /// Renders the setup checklist as a partial for inline embedding in the subscriptions-list
    /// accordion. Lazy-loaded via AJAX on first expand, and re-fetched by the client while a
    /// step is propagating (in place of the standalone page's full reload).
    /// </summary>
    [HttpGet("/Setup/{subscriptionId:guid}/Panel")]
    public async Task<IActionResult> Panel(Guid subscriptionId, CancellationToken ct)
    {
        if (!this.User.Identity.IsAuthenticated)
        {
            return this.Unauthorized();
        }

        if (!this.TryAuthorizeSetup(subscriptionId, out var subscription))
        {
            return this.NotFound();
        }

        var vm = await this.BuildSetupViewModelAsync(subscriptionId, subscription, ct).ConfigureAwait(false);
        return this.SetupPanel(vm);
    }

    /// <summary>
    /// Builds the full <see cref="SetupViewModel"/> for a subscription: queries Function1 for the
    /// tenant region (the authority, self-healing the stored value), then derives each step's state
    /// from the persisted consent + site rows. Shared by the standalone page (<see cref="Index"/>),
    /// the inline <see cref="Panel"/>, and the AJAX action responses. Expensive (a network call and
    /// a possible DB write), so it runs once per subscription on demand -- never eagerly for a list.
    /// </summary>
    private async Task<SetupViewModel> BuildSetupViewModelAsync(
        Guid subscriptionId,
        Marketplace.SaaS.Accelerator.DataAccess.Entities.Subscriptions subscription,
        CancellationToken ct)
    {
        var tenantId = subscription.PurchaserTenantId ?? Guid.Empty;

        // Resubscribe carry-over (region + site list) happens ONCE, at activation, in
        // PendingActivationStatusHandler -- not here. Seeding on panel load re-seeded the previous
        // subscription's sites every time the customer emptied the list, since the predecessor's
        // rows never go away. Setup only reads the result.
        var consent = this.consentRepo.GetByAmpSubscriptionId(subscriptionId);
        var sites = this.siteRepo.ListBySubscription(subscriptionId).ToList();

        // Terms gate first: while it blocks, no later step may be actioned -- including the
        // silent region auto-detect/auto-save below, which is a write on the customer's behalf.
        var terms = this.termsService.GetStatus(subscriptionId);
        var termsBlocking = !terms.IsSatisfied;

        var vm = new SetupViewModel
        {
            AmpSubscriptionId = subscriptionId,
            SubscriptionName = subscription.Name,
            PlanId = subscription.AmpplanId,
            TenantId = tenantId,
            ExistingZoHoCustomer = subscription.ZoHoMigrationDetectedUtc.HasValue,
            AwaitingPublisherActivation = subscription.ZoHoMigrationDetectedUtc.HasValue
                && IsAwaitingPublisherActivation(subscription.SubscriptionStatus),
            Step1 = StepState.Complete,
            TermsBlocking = termsBlocking,
            StepTerms = !terms.Required ? StepState.Complete
                : terms.Accepted ? StepState.Complete
                : terms.IsMisconfigured ? StepState.Failed
                : StepState.NotStarted,
            Terms = new TermsStepViewModel
            {
                Required = terms.Required,
                Accepted = terms.Accepted,
                Misconfigured = terms.IsMisconfigured,
                MicrosoftContract = terms.MicrosoftContract,
                PublisherAmendment = terms.PublisherAmendment,
                AcceptedUtc = terms.Acceptance?.AcceptedUtc,
                AcceptedByUpn = terms.Acceptance?.AcceptedByUpn,
                AcceptedMicrosoftContractUrl = terms.Acceptance?.MicrosoftContractUrl,
                AcceptedMicrosoftContractVersion = terms.Acceptance?.MicrosoftContractVersion,
                AcceptedPublisherAmendmentTitle = terms.Acceptance?.PublisherAmendmentTitle,
                AcceptedPublisherAmendmentUrl = terms.Acceptance?.PublisherAmendmentUrl,
                AcceptedPublisherAmendmentVersion = terms.Acceptance?.PublisherAmendmentVersion,
            },
        };

        // Step 2: region. ALWAYS query Function1 -- it is the authority for a tenant's region; we
        // never short-circuit on a stored AzureRegion. A positively detected region is (re)applied
        // and marked complete on every load, which self-heals any stale or incomplete row. The
        // stored region is used only as a fallback to remember a MANUAL selection that Function1
        // cannot detect; if there's neither a detection nor a prior selection, we show the picker.
        //
        // Terms gate: with no region stored yet, don't even ask Function1 -- a detected region
        // would be auto-saved, and nothing may be actioned before the terms are accepted. A region
        // that IS already stored (e.g. carried over at activation) is still shown as saved.
        if (termsBlocking && consent?.AzureRegion == null)
        {
            vm.Step2 = StepState.Locked;
        }
        else if (tenantId != Guid.Empty)
        {
            var lookup = await this.regionService.GetTenantRegionAsync(tenantId, ct).ConfigureAwait(false);
            vm.TenantMovedToMarketplace = ZoHoTenantGuard.IsAlreadyMarketplace(lookup) == true;
            // A positively detected region is used as-is, even if it isn't in the customer-facing
            // selector list (e.g. an internal/dev region): detection wins over the offered list.
            var detected = !lookup.IsFallback
                && !string.IsNullOrEmpty(lookup.AzRegion)
                && lookup.AzRegion != "?";

            // Backstop for the landing-page ZoHo check (which fails open on a lookup outage). This
            // lookup still reports the tenant's ZoHo provider until R&U switches it to MarketplaceSaaS
            // -- at the next daily reconcile once a region is saved here (or at once via the fan-out
            // for a manually picked region) -- so record it now or the migration banner is lost for
            // good. If the subscription is already active this only flags it and alerts; it can't block.
            if (!vm.ExistingZoHoCustomer && ZoHoTenantGuard.IsExistingZoHoCustomer(lookup))
            {
                vm.ExistingZoHoCustomer = true;
                vm.AwaitingPublisherActivation = IsAwaitingPublisherActivation(subscription.SubscriptionStatus);
                await this.RecordLateZoHoDetectionAsync(subscription, tenantId, lookup, "Setup").ConfigureAwait(false);
            }

            if (vm.AwaitingPublisherActivation)
            {
                // Held for the publisher as an existing ZoHo customer: saving a region now would let
                // R&U's daily reconcile switch the tenant to Marketplace before the publisher has run
                // the migration, and the snapshot it reads does not filter by status. Leave the
                // region step untouched until the subscription is activated.
                vm.Step2 = StepState.Locked;
            }
            else if (detected)
            {
                var storedRegion = consent?.AzureRegion;
                var matches = string.Equals(storedRegion, lookup.AzRegion, StringComparison.OrdinalIgnoreCase);

                // The stored region is never authoritative -- it's just what was picked or last
                // returned. When Function1 disagrees with it, log the discrepancy before we
                // overwrite the AMP DB with Function1's answer.
                if (storedRegion != null && !matches)
                {
                    this.logger.Warn(HttpUtility.HtmlEncode(
                        $"Function1 region '{lookup.AzRegion}' differs from stored '{storedRegion}' for subscription {subscriptionId} (tenant {tenantId}); updating AMP DB to Function1."));
                }

                // Persist + complete only when the stored row doesn't already match and isn't
                // already complete (avoids a write on every page load).
                if (storedRegion == null || !matches || !consent.TenantRegionsFanOutCompleteUtc.HasValue)
                {
                    try
                    {
                        await this.regionService.SaveRegionAsync(
                            subscriptionId, tenantId, lookup.AzRegion, this.CurrentUserEmailAddress, ct).ConfigureAwait(false);
                        consent = this.consentRepo.GetByAmpSubscriptionId(subscriptionId);
                    }
                    catch (Exception ex)
                    {
                        this.logger.LogError(HttpUtility.HtmlEncode(
                            $"Auto-complete of detected region '{lookup.AzRegion}' failed for {subscriptionId}: {ex.Message}"));
                    }
                }
            }
            else if (consent?.AzureRegion == null && vm.ExistingZoHoCustomer)
            {
                // An existing ZoHo customer already has a region: its data lives in that region's
                // database, and moving region is a separate manual database move. A hand-picked
                // region would fan out at once, flip the tenant to Marketplace and overwrite its
                // AzureRegion in every master. So never offer the picker -- the lookup has failed
                // (or the TenantRegions row has no region); ask the customer to come back later.
                vm.Step2 = StepState.NotStarted;
                vm.RegionPicker = new RegionPickerViewModel
                {
                    Mode = RegionPickerViewModel.ExistingRegionUnconfirmedMode,
                    ErrorMessage = lookup.Error,
                };
                this.logger.Error(HttpUtility.HtmlEncode(
                    $"Existing ZoHo customer {subscriptionId} (tenant {tenantId}): region not confirmed by Function1 (AzRegion '{lookup.AzRegion}', fallback {lookup.IsFallback}); region picker withheld. {lookup.Error}"));
            }
            else if (consent?.AzureRegion == null)
            {
                // Function1 can't identify the region and none was previously selected -> manual pick.
                vm.Step2 = StepState.NotStarted;
                vm.RegionPicker = new RegionPickerViewModel
                {
                    Mode = lookup.IsFallback ? "fallback" : "picker",
                    Selectors = lookup.AzureRegionSelectors ?? new(),
                    ErrorMessage = lookup.Error,
                };
            }
            // else: not detected but a region was previously selected -> fall through to "saved".
        }
        else if (consent?.AzureRegion == null)
        {
            vm.Step2 = StepState.NotStarted;
            vm.RegionPicker = new RegionPickerViewModel
            {
                Mode = "fallback",
                ErrorMessage = "Subscription has no purchaser tenant id; cannot query Function1.",
            };
        }

        if (consent?.AzureRegion != null)
        {
            var fanOutComplete = consent.TenantRegionsFanOutCompleteUtc.HasValue;
            // The fan-out is a synchronous one-shot with NO outbox retry, so a recorded failure is
            // terminal -- surface it as Failed with the reason instead of an endless "propagating…".
            var fanOutFailed = !fanOutComplete && !string.IsNullOrEmpty(consent.FanOutFailureRegions);
            vm.Step2 = fanOutComplete
                ? StepState.Complete
                : (fanOutFailed ? StepState.Failed : StepState.InProgress);
            vm.RegionPicker = new RegionPickerViewModel
            {
                Mode = "saved",
                SelectedRegion = consent.AzureRegion,
                SelectedRegionFriendly = consent.AzureRegion,
                FanOutComplete = fanOutComplete,
                SelectedUtc = consent.AzureRegionSelectedUtc,
                SelectedByUpn = consent.AzureRegionSelectedByUpn,
                ErrorMessage = fanOutFailed ? consent.FanOutFailureRegions : null,
            };
        }

        // Step 3 gating: region row persisted (fan-out in flight is OK)
        var regionSelected = consent?.AzureRegion != null;
        if (!regionSelected)
        {
            vm.Step3 = StepState.Locked;
        }
        else
        {
            vm.Step3 = consent.RuntimeAppConsentedUtc.HasValue ? StepState.Complete : StepState.NotStarted;
        }
        vm.Consent = new ConsentStepViewModel
        {
            Granted = consent?.RuntimeAppConsentedUtc.HasValue ?? false,
            GrantedUtc = consent?.RuntimeAppConsentedUtc,
            GrantedByUpn = consent?.ConsentedByUpn,
        };

        // Step 4 gating: region fan-out complete + consent done. Once unlocked, the step is
        // Complete only when every enrolled site has been granted; a Pending or Failed site
        // keeps it InProgress (the failed row stays actionable via its Grant button).
        var step4Unlocked = consent?.TenantRegionsFanOutCompleteUtc.HasValue == true
                          && consent?.RuntimeAppConsentedUtc.HasValue == true;
        if (!step4Unlocked)
        {
            vm.Step4 = StepState.Locked;
        }
        else if (!sites.Any())
        {
            vm.Step4 = StepState.NotStarted;
        }
        else if (sites.All(s => string.Equals(s.Status, "Granted", StringComparison.OrdinalIgnoreCase)))
        {
            vm.Step4 = StepState.Complete;
        }
        else
        {
            vm.Step4 = StepState.InProgress;
        }

        vm.Sites = sites.Select(s => new SiteRowViewModel
        {
            Id = s.Id,
            SharePointSiteUrl = s.SharePointSiteUrl,
            Status = s.Status,
            CurrentRole = s.CurrentRole,
            GrantedUtc = s.GrantedUtc,
            FailureReason = s.FailureReason,
            CanDowngrade = s.CurrentRole == "manage" && s.GrantedUtc.HasValue,
            CanReelevate = s.CurrentRole == "read",
        }).ToList();

        // Step 5 gating: the Teams activity app is a SECOND tenant consent (mandatory -- Teams
        // activity notifications can't be sent without it). Its only real prerequisite is that the
        // tenant is known + runtime consent has established tenant trust; it does not depend on sites.
        if (consent?.RuntimeAppConsentedUtc.HasValue != true)
        {
            vm.Step5 = StepState.Locked;
        }
        else
        {
            vm.Step5 = consent.TeamsActivityAppConsentedUtc.HasValue ? StepState.Complete : StepState.NotStarted;
        }
        vm.TeamsActivity = new ConsentStepViewModel
        {
            Granted = consent?.TeamsActivityAppConsentedUtc.HasValue ?? false,
            GrantedUtc = consent?.TeamsActivityAppConsentedUtc,
            GrantedByUpn = consent?.TeamsActivityConsentedByUpn,
        };

        // Carried-over sites appear pre-filled and Pending with no hint as to why they need
        // re-granting. Derived from state rather than a seed count, since seeding now happens at
        // activation: the region was carried over AND every site is still un-granted. Clears as
        // soon as the customer grants one site or removes them all. Not shown when a real flash
        // (an action result) is already set.
        var carriedOver = string.Equals(consent?.AzureRegionSelectedByUpn, SetupCarryOverService.RegionCarryOverActor, StringComparison.Ordinal)
            && sites.Count > 0
            && sites.All(s => s.GrantedUtc == null);
        if (carriedOver && string.IsNullOrEmpty(vm.FlashMessage))
        {
            vm.FlashMessage = sites.Count == 1
                ? "We've brought the site from your previous subscription across. Its permissions need granting again -- click Grant access to restore it."
                : $"We've brought the {sites.Count} sites from your previous subscription across. Their permissions need granting again -- click Grant access on each to restore them.";
        }

        // Terms gate: anything not already done (or in flight) is Locked until the terms are
        // accepted. Completed steps stay Complete -- an existing tenant is never shown as regressed.
        if (termsBlocking)
        {
            vm.Step2 = LockUnlessDone(vm.Step2);
            vm.Step3 = LockUnlessDone(vm.Step3);
            vm.Step4 = LockUnlessDone(vm.Step4);
            vm.Step5 = LockUnlessDone(vm.Step5);
        }

        return vm;
    }

    /// <summary>
    /// Emails the publisher that Setup caught an existing ZoHo customer the landing page missed.
    /// Sent once: the caller only reaches here when the flag was newly set. Never throws -- a mail
    /// failure must not break the Setup page; the Error log and ApplicationLog row remain.
    /// </summary>
    /// <summary>
    /// Flags a ZoHo tenant that the landing page missed and, the first time only, logs it and emails
    /// the publisher. Returns true when this call newly set the flag.
    /// </summary>
    private async Task<bool> RecordLateZoHoDetectionAsync(
        Marketplace.SaaS.Accelerator.DataAccess.Entities.Subscriptions subscription,
        Guid tenantId,
        TenantRegionInfo lookup,
        string where)
    {
        var subscriptionId = subscription.AmpsubscriptionId;
        if (!this.subscriptionRepo.MarkZoHoMigrationDetected(subscriptionId, DateTime.UtcNow))
        {
            return false;
        }

        var message = $"Existing ZoHo customer detected at {where} (missed at landing): subscription {subscriptionId} ({subscription.SubscriptionStatus}), tenant {tenantId}, R&U region {lookup?.AzRegion}. "
            + "If already activated it is now billed by both ZoHo and Microsoft -- follow the ZoHo -> Marketplace migration runbook now.";
        this.logger.Error(HttpUtility.HtmlEncode(message));
        try
        {
            await this.applicationLogService.AddApplicationLog(message).ConfigureAwait(false);
        }
        catch (Exception logEx)
        {
            this.logger.Error($"Could not write the late-ZoHo-detection ApplicationLog row for {subscriptionId}: {logEx.Message}", logEx);
        }

        this.SendLateZoHoDetectionAlert(subscription, tenantId, lookup?.AzRegion, ZoHoTenantGuard.IsAlreadyMarketplace(lookup));
        return true;
    }

    private void SendLateZoHoDetectionAlert(Marketplace.SaaS.Accelerator.DataAccess.Entities.Subscriptions subscription, Guid tenantId, string region, bool? tenantAlreadyMarketplace)
    {
        try
        {
            var template = this.emailTemplateRepository.GetTemplateForStatus(ActivationHoldEmail.PublisherAlertTemplateStatus);
            var content = ActivationHoldEmail.ForLateZoHoDetection(
                template,
                this.applicationConfigRepository,
                subscription.AmpsubscriptionId,
                subscription.Name,
                subscription.SubscriptionStatus,
                tenantId,
                region,
                subscription.AmpplanId,
                tenantAlreadyMarketplace);
            if (content == null)
            {
                this.logger.Error(HttpUtility.HtmlEncode(
                    $"Late ZoHo detection for {subscription.AmpsubscriptionId} NOT emailed: the {ActivationHoldEmail.PublisherAlertTemplateStatus} email template has no recipients."));
                return;
            }

            this.emailService.SendEmail(content);
        }
        catch (Exception ex)
        {
            this.logger.Error($"Late ZoHo detection email failed for {subscription.AmpsubscriptionId}: {ex.Message}", ex);
        }
    }

    private static StepState LockUnlessDone(StepState state) =>
        state == StepState.Complete || state == StepState.InProgress ? state : StepState.Locked;

    [HttpPost("/Setup/{subscriptionId:guid}/Terms")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Terms(Guid subscriptionId, bool microsoftContractAccepted, bool publisherAmendmentAccepted, CancellationToken ct)
    {
        var result = this.TermsCore(subscriptionId, microsoftContractAccepted, publisherAmendmentAccepted);
        return await this.FinishInlineAsync(subscriptionId, result, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Records the customer's agreement to the Microsoft Standard Contract and the publisher
    /// amendment. Both boxes must be ticked (the browser enforces this via <c>required</c>; the
    /// service enforces it regardless). Who / when / which document versions are persisted on an
    /// append-only row, audit-logged against the subscription, and confirmed by email.
    /// </summary>
    private IActionResult TermsCore(Guid subscriptionId, bool microsoftContractAccepted, bool publisherAmendmentAccepted)
    {
        if (!this.User.Identity.IsAuthenticated)
        {
            return this.RedirectToAction("Index", "Home");
        }

        if (!this.TryAuthorizeSetup(subscriptionId, out _))
        {
            return this.SetupAccessDenied();
        }

        // Behind App Service the socket peer is the front end; the client is in X-Forwarded-For.
        var forwardedFor = this.Request.Headers["X-Forwarded-For"].ToString();
        var ip = string.IsNullOrWhiteSpace(forwardedFor)
            ? this.HttpContext.Connection.RemoteIpAddress?.ToString()
            : forwardedFor.Split(',')[0].Trim();

        var result = this.termsService.Record(subscriptionId, new TermsAcceptanceRequest
        {
            MicrosoftContractAccepted = microsoftContractAccepted,
            PublisherAmendmentAccepted = publisherAmendmentAccepted,
            AcceptedByUpn = this.CurrentUserEmailAddress,
            AcceptedByObjectId = this.CurrentUserObjectId,
            AcceptedByDisplayName = this.CurrentUserName,
            IpAddress = ip,
            UserAgent = this.Request.Headers.UserAgent.ToString(),
            Source = "Setup",
        });

        if (result.Success)
        {
            this.logger.Info(HttpUtility.HtmlEncode(
                $"Terms accepted for subscription {subscriptionId} by {this.CurrentUserEmailAddress}"));
            this.TempData["FlashMessage"] = "Thank you. Your agreement has been recorded and a confirmation email is on its way.";
        }
        else
        {
            this.TempData["FlashMessage"] = result.Error;
            this.TempData["FlashIsError"] = true;
        }

        return this.RedirectToAction(nameof(Index), new { subscriptionId });
    }

    /// <summary>
    /// Renders the inline setup checklist partial, flagging the ViewData so the step partials
    /// know they're embedded in the subscriptions list (and carry a returnTo=list hint on their
    /// OAuth links). Used for the lazy-load, the polling refresh, and AJAX action responses.
    /// </summary>
    private IActionResult SetupPanel(SetupViewModel vm)
    {
        this.ViewData["Inline"] = true;
        return this.PartialView("_SetupChecklist", vm);
    }

    /// <summary>True when the request came from the inline accordion's fetch() calls.</summary>
    private bool IsAjaxRequest() =>
        string.Equals(this.Request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Terminal result for a mutating setup action, given the result its core produced. For a
    /// normal request the core's result (a PRG redirect to the standalone page) is returned
    /// unchanged. For an inline (AJAX) request: the normal redirect-to-<see cref="Index"/> is
    /// converted to an in-place re-render of the checklist partial (lifting any TempData flash the
    /// action set onto the model), and any OTHER redirect -- an auth bounce or an interactive-consent
    /// resume -- is handed to the client as a JSON { requiresRedirect, url } to navigate to as a full
    /// page (an XHR can't follow a 302 into the Microsoft sign-in flow).
    /// </summary>
    private async Task<IActionResult> FinishInlineAsync(Guid subscriptionId, IActionResult coreResult, CancellationToken ct)
    {
        if (!this.IsAjaxRequest())
        {
            return coreResult;
        }

        if (coreResult is RedirectToActionResult rr
            && rr.ControllerName == null
            && string.Equals(rr.ActionName, nameof(Index), StringComparison.Ordinal)
            && this.TryAuthorizeSetup(subscriptionId, out var subscription))
        {
            var vm = await this.BuildSetupViewModelAsync(subscriptionId, subscription, ct).ConfigureAwait(false);
            if (this.TempData["FlashMessage"] is string flash)
            {
                vm.FlashMessage = flash;
                vm.FlashIsError = this.TempData["FlashIsError"] is bool b && b;
            }

            return this.SetupPanel(vm);
        }

        return this.InlineRedirectJson(coreResult);
    }

    /// <summary>
    /// Wraps a redirect as a JSON { requiresRedirect, url } so the inline accordion's fetch() can
    /// perform it as a full-page navigation (used for interactive-consent resume and auth bounces).
    /// </summary>
    private IActionResult InlineRedirectJson(IActionResult redirect)
    {
        var url = redirect switch
        {
            RedirectToActionResult r => this.Url.Action(r.ActionName, r.ControllerName, r.RouteValues),
            RedirectResult rd => rd.Url,
            _ => null,
        };
        return this.Json(new { requiresRedirect = true, url = url ?? this.Url.Action(nameof(Index), new { }) });
    }

    [HttpPost("/Setup/{subscriptionId:guid}/Region")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Region(Guid subscriptionId, string azureRegion, CancellationToken ct)
    {
        var result = await this.RegionCoreAsync(subscriptionId, azureRegion, ct).ConfigureAwait(false);
        return await this.FinishInlineAsync(subscriptionId, result, ct).ConfigureAwait(false);
    }

    private async Task<IActionResult> RegionCoreAsync(Guid subscriptionId, string azureRegion, CancellationToken ct)
    {
        if (!this.User.Identity.IsAuthenticated)
        {
            return this.RedirectToAction("Index", "Home");
        }

        if (!this.TryAuthorizeSetup(subscriptionId, out var subscription))
        {
            return this.SetupAccessDenied();
        }

        if (this.TermsGateBlocks(subscriptionId, out var termsBlocked))
        {
            return termsBlocked;
        }

        // An existing ZoHo customer still waiting for the publisher: the fan-out below would switch
        // the tenant to Marketplace immediately, ahead of the migration pre-checks.
        if (subscription.ZoHoMigrationDetectedUtc.HasValue && IsAwaitingPublisherActivation(subscription.SubscriptionStatus))
        {
            this.TempData["FlashMessage"] = "This subscription is waiting for the publisher to activate it. You can choose the region once it is active.";
            this.TempData["FlashIsError"] = true;
            return this.RedirectToAction(nameof(Index), new { subscriptionId });
        }

        // An existing ZoHo customer keeps the region its data already lives in. Setup saves the
        // detected region itself (no fan-out; R&U's daily reconcile then switches the tenant); a
        // posted region would fan out at once and could re-home the tenant away from its database.
        if (subscription.ZoHoMigrationDetectedUtc.HasValue)
        {
            this.logger.Warn(HttpUtility.HtmlEncode(
                $"Region POST refused for existing ZoHo customer {subscriptionId} (posted '{azureRegion}')."));
            this.TempData["FlashMessage"] = ExistingRegionUnconfirmedMessage;
            this.TempData["FlashIsError"] = true;
            return this.RedirectToAction(nameof(Index), new { subscriptionId });
        }

        if (string.IsNullOrWhiteSpace(azureRegion))
        {
            this.TempData["FlashMessage"] = "Please choose a region.";
            this.TempData["FlashIsError"] = true;
            return this.RedirectToAction(nameof(Index), new { subscriptionId });
        }

        var tenantId = subscription.PurchaserTenantId ?? Guid.Empty;
        if (tenantId == Guid.Empty)
        {
            this.TempData["FlashMessage"] = "This subscription has no tenant id; contact support.";
            this.TempData["FlashIsError"] = true;
            return this.RedirectToAction(nameof(Index), new { subscriptionId });
        }

        // Validate against the selector list (refuse arbitrary values).
        var lookup = await this.regionService.GetTenantRegionAsync(tenantId, ct).ConfigureAwait(false);

        // Last line of defence for an existing ZoHo customer that every earlier lookup missed: a
        // posted region fans out at once, switches the tenant to Marketplace and overwrites its
        // AzureRegion, which can point it away from its database. Flag it, alert as the page load
        // does, save nothing and refuse.
        if (ZoHoTenantGuard.IsExistingZoHoCustomer(lookup))
        {
            await this.RecordLateZoHoDetectionAsync(subscription, tenantId, lookup, "Setup region save").ConfigureAwait(false);
            this.logger.Warn(HttpUtility.HtmlEncode(
                $"Region POST refused for {subscriptionId}: the lookup identifies an existing ZoHo customer (posted '{azureRegion}', R&U region '{lookup.AzRegion}')."));
            this.TempData["FlashMessage"] = ExistingRegionUnconfirmedMessage;
            this.TempData["FlashIsError"] = true;
            return this.RedirectToAction(nameof(Index), new { subscriptionId });
        }

        if (lookup.AzureRegionSelectors == null
            || !lookup.AzureRegionSelectors.Any(s => string.Equals(s.Key, azureRegion, StringComparison.OrdinalIgnoreCase)))
        {
            this.TempData["FlashMessage"] = $"'{azureRegion}' is not in the allowed region list.";
            this.TempData["FlashIsError"] = true;
            return this.RedirectToAction(nameof(Index), new { subscriptionId });
        }

        try
        {
            // Manual selection: push to the fan-out endpoint now and wait. Only a confirmed
            // delivery marks Step 2 complete.
            var propagated = await this.regionService.SaveRegionAndFanOutAsync(
                subscriptionId,
                tenantId,
                azureRegion,
                this.CurrentUserEmailAddress,
                ct).ConfigureAwait(false);

            if (propagated)
            {
                this.TempData["FlashMessage"] = "Region saved and propagated to all regions.";
            }
            else
            {
                this.TempData["FlashMessage"] = "Region saved, but propagation to all regions did not complete. Please try again.";
                this.TempData["FlashIsError"] = true;
            }
        }
        catch (Exception ex)
        {
            this.logger.LogError($"Region save failed for {subscriptionId}: {ex.Message}");
            this.TempData["FlashMessage"] = "Could not save your region. Please try again.";
            this.TempData["FlashIsError"] = true;
        }

        return this.RedirectToAction(nameof(Index), new { subscriptionId });
    }

    [HttpGet("/Setup/{subscriptionId:guid}/Consent")]
    public IActionResult Consent(Guid subscriptionId, string returnTo = null)
    {
        if (!this.User.Identity.IsAuthenticated)
        {
            return this.RedirectToAction("Index", "Home");
        }

        if (!this.TryAuthorizeSetup(subscriptionId, out var subscription))
        {
            return this.SetupAccessDenied();
        }

        if (this.TermsGateBlocks(subscriptionId, out var termsBlocked))
        {
            return termsBlocked;
        }

        // Remember whether the flow began in the subscriptions-list accordion so the callback can
        // return the user there. TempData survives the external round-trip to Microsoft (cookie-backed).
        var toList = string.Equals(returnTo, "list", StringComparison.OrdinalIgnoreCase);
        if (toList)
        {
            this.TempData["SetupConsentReturnList"] = true;
        }

        var tenantId = subscription.PurchaserTenantId ?? Guid.Empty;
        if (tenantId == Guid.Empty)
        {
            this.TempData["FlashMessage"] = "This subscription has no tenant id; contact support.";
            this.TempData["FlashIsError"] = true;
            return this.RedirectAfterSetupFlow(subscriptionId, toList);
        }

        var callbackUri = $"{this.Request.Scheme}://{this.Request.Host}/api/setup/consent-callback";
        string url;
        try
        {
            url = this.consentService.BuildConsentUrl(tenantId, subscriptionId, callbackUri);
        }
        catch (InvalidOperationException ex)
        {
            this.logger.LogError($"BuildConsentUrl failed: {ex.Message}");
            this.TempData["FlashMessage"] = "Tenant consent is not configured on this Accelerator. Contact support.";
            this.TempData["FlashIsError"] = true;
            return this.RedirectAfterSetupFlow(subscriptionId, toList);
        }

        return this.Redirect(url);
    }

    /// <summary>
    /// Synchronous redirect target for the consent/teams GET actions: back to the subscriptions
    /// list (panel re-opened) when the flow began there, otherwise the standalone setup page.
    /// </summary>
    private IActionResult RedirectAfterSetupFlow(Guid subscriptionId, bool toList)
        => toList
            ? this.RedirectToAction("Subscriptions", "Home", new { expand = subscriptionId })
            : this.RedirectToAction(nameof(Index), new { subscriptionId });

    /// <summary>
    /// Post-callback redirect target for the OAuth consent flows: honours the returnTo=list hint
    /// stashed in TempData by the originating GET (consumed here), so the user lands back where
    /// the flow began.
    /// </summary>
    private IActionResult RedirectAfterConsentCallback(Guid subscriptionId)
        => this.TempData["SetupConsentReturnList"] is bool b && b
            ? this.RedirectToAction("Subscriptions", "Home", new { expand = subscriptionId })
            : this.RedirectToAction(nameof(Index), new { subscriptionId });

    [HttpGet("/api/setup/consent-callback")]
    public async Task<IActionResult> ConsentCallback(
        string state,
        string admin_consent,
        string tenant,
        string error,
        string error_description,
        CancellationToken ct)
    {
        var subscriptionId = this.consentService.ValidateCallbackState(state);
        if (subscriptionId == null)
        {
            this.logger.LogError("Consent callback received invalid or expired state");
            return this.RedirectToAction("Index", "Home");
        }

        var sub = this.subscriptionRepo.GetById(subscriptionId.Value);
        if (sub == null)
        {
            return this.RedirectToAction("Index", "Home");
        }

        if (!string.IsNullOrEmpty(error))
        {
            this.logger.LogError($"Consent callback error for {subscriptionId}: {error} - {error_description}");
            this.TempData["FlashMessage"] = $"Consent was not granted: {error}";
            this.TempData["FlashIsError"] = true;
            return this.RedirectAfterConsentCallback(subscriptionId.Value);
        }

        var granted = string.Equals(admin_consent, "True", StringComparison.OrdinalIgnoreCase);
        if (!granted)
        {
            this.TempData["FlashMessage"] = "Consent was not granted.";
            this.TempData["FlashIsError"] = true;
            return this.RedirectAfterConsentCallback(subscriptionId.Value);
        }

        await this.consentService.RecordConsentAsync(
            subscriptionId.Value,
            this.CurrentUserEmailAddress,
            objectId: null,
            ct).ConfigureAwait(false);

        this.TempData["FlashMessage"] = "Tenant consent recorded.";
        return this.RedirectAfterConsentCallback(subscriptionId.Value);
    }

    [HttpGet("/Setup/{subscriptionId:guid}/TeamsActivity")]
    public IActionResult TeamsActivity(Guid subscriptionId, string returnTo = null)
    {
        if (!this.User.Identity.IsAuthenticated)
        {
            return this.RedirectToAction("Index", "Home");
        }

        if (!this.TryAuthorizeSetup(subscriptionId, out var subscription))
        {
            return this.SetupAccessDenied();
        }

        if (this.TermsGateBlocks(subscriptionId, out var termsBlocked))
        {
            return termsBlocked;
        }

        var toList = string.Equals(returnTo, "list", StringComparison.OrdinalIgnoreCase);
        if (toList)
        {
            this.TempData["SetupConsentReturnList"] = true;
        }

        var tenantId = subscription.PurchaserTenantId ?? Guid.Empty;
        if (tenantId == Guid.Empty)
        {
            this.TempData["FlashMessage"] = "This subscription has no tenant id; contact support.";
            this.TempData["FlashIsError"] = true;
            return this.RedirectAfterSetupFlow(subscriptionId, toList);
        }

        var callbackUri = $"{this.Request.Scheme}://{this.Request.Host}/api/setup/teams-consent-callback";
        string url;
        try
        {
            url = this.consentService.BuildTeamsActivityConsentUrl(tenantId, subscriptionId, callbackUri);
        }
        catch (InvalidOperationException ex)
        {
            this.logger.LogError($"BuildTeamsActivityConsentUrl failed: {ex.Message}");
            this.TempData["FlashMessage"] = "The Teams activity app is not configured on this Accelerator. Contact support.";
            this.TempData["FlashIsError"] = true;
            return this.RedirectAfterSetupFlow(subscriptionId, toList);
        }

        return this.Redirect(url);
    }

    [HttpGet("/api/setup/teams-consent-callback")]
    public async Task<IActionResult> TeamsActivityConsentCallback(
        string state,
        string admin_consent,
        string tenant,
        string error,
        string error_description,
        CancellationToken ct)
    {
        var subscriptionId = this.consentService.ValidateCallbackState(state);
        if (subscriptionId == null)
        {
            this.logger.LogError("Teams consent callback received invalid or expired state");
            return this.RedirectToAction("Index", "Home");
        }

        var sub = this.subscriptionRepo.GetById(subscriptionId.Value);
        if (sub == null)
        {
            return this.RedirectToAction("Index", "Home");
        }

        if (!string.IsNullOrEmpty(error))
        {
            this.logger.LogError($"Teams consent callback error for {subscriptionId}: {error} - {error_description}");
            this.TempData["FlashMessage"] = $"Teams activity consent was not granted: {error}";
            this.TempData["FlashIsError"] = true;
            return this.RedirectAfterConsentCallback(subscriptionId.Value);
        }

        var granted = string.Equals(admin_consent, "True", StringComparison.OrdinalIgnoreCase);
        if (!granted)
        {
            this.TempData["FlashMessage"] = "Teams activity consent was not granted.";
            this.TempData["FlashIsError"] = true;
            return this.RedirectAfterConsentCallback(subscriptionId.Value);
        }

        await this.consentService.RecordTeamsActivityConsentAsync(
            subscriptionId.Value,
            this.CurrentUserEmailAddress,
            objectId: null,
            ct).ConfigureAwait(false);

        this.TempData["FlashMessage"] = "Teams activity app consent recorded.";
        return this.RedirectAfterConsentCallback(subscriptionId.Value);
    }

    [HttpGet("/Setup/{subscriptionId:guid}/Status.json")]
    public IActionResult Status(Guid subscriptionId)
    {
        if (!this.User.Identity.IsAuthenticated)
        {
            return this.Unauthorized();
        }

        if (!this.TryAuthorizeSetup(subscriptionId, out _))
        {
            return this.NotFound();
        }

        var consent = this.consentRepo.GetByAmpSubscriptionId(subscriptionId);
        var sites = this.siteRepo.ListBySubscription(subscriptionId);
        var terms = this.termsService.GetStatus(subscriptionId);
        return this.Json(new
        {
            termsRequired = terms.Required,
            termsAccepted = terms.Accepted,
            regionSelected = consent?.AzureRegion != null,
            regionFanOutComplete = consent?.TenantRegionsFanOutCompleteUtc.HasValue ?? false,
            // Non-null only when the one-shot fan-out failed and hasn't since completed -- lets the poller
            // stop spinning "propagating…" and show the reason.
            regionFanOutFailure = (consent?.TenantRegionsFanOutCompleteUtc.HasValue ?? false)
                ? null
                : consent?.FanOutFailureRegions,
            consented = consent?.RuntimeAppConsentedUtc.HasValue ?? false,
            teamsActivityConsented = consent?.TeamsActivityAppConsentedUtc.HasValue ?? false,
            sites = sites.Select(s => new
            {
                id = s.Id,
                url = s.SharePointSiteUrl,
                status = s.Status,
                role = s.CurrentRole,
            }),
        });
    }

    [HttpPost("/Setup/{subscriptionId:guid}/AddSite")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> AddSite(Guid subscriptionId, string sharePointSiteUrl, CancellationToken ct)
        => this.RunAddSiteOrChallengeAsync(subscriptionId, sharePointSiteUrl, ct);

    /// <summary>
    /// POST wrapper for AddSite. Validating the URL against Graph needs a delegated token; if
    /// it can't be acquired silently the core throws <see cref="MicrosoftIdentityWebChallengeUserException"/>,
    /// which we hand off to the GET <see cref="ResumeAddSite"/> action for interactive consent
    /// (the entered URL is carried through on the query string), mirroring the grant flow.
    /// </summary>
    private async Task<IActionResult> RunAddSiteOrChallengeAsync(Guid subscriptionId, string sharePointSiteUrl, CancellationToken ct)
    {
        try
        {
            var result = await this.AddSiteCoreAsync(subscriptionId, sharePointSiteUrl, ct).ConfigureAwait(false);
            return await this.FinishInlineAsync(subscriptionId, result, ct).ConfigureAwait(false);
        }
        catch (MicrosoftIdentityWebChallengeUserException)
        {
            var resume = this.RedirectToAction(nameof(ResumeAddSite), new { subscriptionId, sharePointSiteUrl });
            return this.IsAjaxRequest() ? this.InlineRedirectJson(resume) : resume;
        }
    }

    /// <summary>
    /// Post-interactive-consent resume target for AddSite. Reached only via redirect from
    /// <see cref="RunAddSiteOrChallengeAsync"/>; [AuthorizeForScopes] drives the sign-in and
    /// returns the user here with the site URL intact, by which point the delegated token is
    /// cached and validation can complete.
    /// </summary>
    [HttpGet("/Setup/{subscriptionId:guid}/AddSite/Resume")]
    [AuthorizeForScopes(Scopes = new[] { "https://graph.microsoft.com/Sites.FullControl.All" })]
    public Task<IActionResult> ResumeAddSite(Guid subscriptionId, string sharePointSiteUrl, CancellationToken ct)
        => this.AddSiteCoreAsync(subscriptionId, sharePointSiteUrl, ct);

    /// <summary>
    /// Validates the supplied URL against Microsoft Graph and, only if the site actually
    /// exists, enrolls it -- storing the resolved Graph site id so the later Grant step
    /// doesn't have to resolve it again. A URL that doesn't resolve is rejected with an error
    /// and no row is created.
    /// </summary>
    private async Task<IActionResult> AddSiteCoreAsync(Guid subscriptionId, string sharePointSiteUrl, CancellationToken ct)
    {
        if (!this.User.Identity.IsAuthenticated)
        {
            return this.RedirectToAction("Index", "Home");
        }

        if (!this.TryAuthorizeSetup(subscriptionId, out _))
        {
            return this.SetupAccessDenied();
        }

        if (this.TermsGateBlocks(subscriptionId, out var termsBlocked))
        {
            return termsBlocked;
        }

        if (string.IsNullOrWhiteSpace(sharePointSiteUrl))
        {
            this.TempData["FlashMessage"] = "Please enter a SharePoint site URL.";
            this.TempData["FlashIsError"] = true;
            return this.RedirectToAction(nameof(Index), new { subscriptionId });
        }

        if (!Uri.TryCreate(sharePointSiteUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            this.TempData["FlashMessage"] = "Site URL must be an absolute HTTP/HTTPS URL.";
            this.TempData["FlashIsError"] = true;
            return this.RedirectToAction(nameof(Index), new { subscriptionId });
        }

        var canonicalUrl = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');

        // Refuse duplicate enrollment of the same URL on the same subscription.
        if (this.siteRepo.ListBySubscription(subscriptionId)
            .Any(s => string.Equals(s.SharePointSiteUrl, canonicalUrl, StringComparison.OrdinalIgnoreCase)))
        {
            this.TempData["FlashMessage"] = $"Site '{canonicalUrl}' is already enrolled.";
            this.TempData["FlashIsError"] = true;
            return this.RedirectToAction(nameof(Index), new { subscriptionId });
        }

        // Delegated Graph token to verify the site exists. A silent-acquisition failure throws
        // MicrosoftIdentityWebChallengeUserException, which we let propagate so the POST wrapper /
        // resume action can prompt for interactive consent; other token errors are non-fatal here.
        string token;
        try
        {
            token = await this.tokenAcquisition
                .GetAccessTokenForUserAsync(SitePermissionScopes)
                .ConfigureAwait(false);
        }
        catch (MicrosoftIdentityWebChallengeUserException)
        {
            throw;
        }
        catch (Exception ex)
        {
            this.logger.LogError(HttpUtility.HtmlEncode($"AddSite token acquisition failed for {subscriptionId}: {ex.Message}"));
            this.TempData["FlashMessage"] = "Couldn't verify the site right now. Please try again.";
            this.TempData["FlashIsError"] = true;
            return this.RedirectToAction(nameof(Index), new { subscriptionId });
        }

        // Resolve the URL to a Graph site id. A non-existent site 404s here -> reject without
        // creating a row, so only real sites get enrolled.
        string graphSiteId;
        try
        {
            graphSiteId = await this.sitePermissionService
                .ResolveGraphSiteIdAsync(canonicalUrl, token, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger.LogError(HttpUtility.HtmlEncode($"AddSite site lookup failed for {subscriptionId} {canonicalUrl}: {ex.Message}"));
            this.TempData["FlashMessage"] = $"Couldn't find a SharePoint site at '{canonicalUrl}'. Check the URL and try again.";
            this.TempData["FlashIsError"] = true;
            return this.RedirectToAction(nameof(Index), new { subscriptionId });
        }

        var site = new Marketplace.SaaS.Accelerator.DataAccess.Entities.SubscriptionSite
        {
            AmpSubscriptionId = subscriptionId,
            SharePointSiteUrl = canonicalUrl,
            GraphSiteId = graphSiteId,
            Status = "Pending",
            CreatedUtc = DateTime.UtcNow,
        };
        this.siteRepo.Save(site);

        this.logger.Info(HttpUtility.HtmlEncode($"Setup site enrolled: {subscriptionId} {canonicalUrl} by {this.CurrentUserEmailAddress}"));
        this.TempData["FlashMessage"] = $"Site '{canonicalUrl}' verified and enrolled. Click Grant access to grant permissions.";
        return this.RedirectToAction(nameof(Index), new { subscriptionId });
    }

    [HttpPost("/Setup/{subscriptionId:guid}/Sites/{siteId:int}/Delete")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> RemoveSite(Guid subscriptionId, int siteId, CancellationToken ct)
        => this.RunRemoveSiteOrChallengeAsync(subscriptionId, siteId, ct);

    /// <summary>
    /// POST wrapper for RemoveSite. Revoking the runtime app's per-site grant needs a delegated
    /// Graph token; a silent-acquisition failure throws
    /// <see cref="MicrosoftIdentityWebChallengeUserException"/>, which we hand off to the GET
    /// <see cref="ResumeRemoveSite"/> action for interactive consent, mirroring the grant flow.
    /// </summary>
    private async Task<IActionResult> RunRemoveSiteOrChallengeAsync(Guid subscriptionId, int siteId, CancellationToken ct)
    {
        try
        {
            var result = await this.RemoveSiteCoreAsync(subscriptionId, siteId, ct).ConfigureAwait(false);
            return await this.FinishInlineAsync(subscriptionId, result, ct).ConfigureAwait(false);
        }
        catch (MicrosoftIdentityWebChallengeUserException)
        {
            var resume = this.RedirectToAction(nameof(ResumeRemoveSite), new { subscriptionId, siteId });
            return this.IsAjaxRequest() ? this.InlineRedirectJson(resume) : resume;
        }
    }

    /// <summary>
    /// Post-interactive-consent resume target for RemoveSite. Reached only via redirect from
    /// <see cref="RunRemoveSiteOrChallengeAsync"/>; [AuthorizeForScopes] drives the sign-in and
    /// returns the user here, by which point the delegated token is cached and the revoke +
    /// delete can complete. Access is still gated by the tenant ownership check inside the core.
    /// </summary>
    [HttpGet("/Setup/{subscriptionId:guid}/Sites/{siteId:int}/Delete/Resume")]
    [AuthorizeForScopes(Scopes = new[] { "https://graph.microsoft.com/Sites.FullControl.All" })]
    public Task<IActionResult> ResumeRemoveSite(Guid subscriptionId, int siteId, CancellationToken ct)
        => this.RemoveSiteCoreAsync(subscriptionId, siteId, ct);

    /// <summary>
    /// Revokes the runtime app's per-site grant in Graph (when one exists) and then hard-removes
    /// the enrollment row. If the revoke fails the row is left intact so the customer can retry --
    /// we never drop the row while the app could still hold access to the site.
    /// </summary>
    private async Task<IActionResult> RemoveSiteCoreAsync(Guid subscriptionId, int siteId, CancellationToken ct)
    {
        if (!this.User.Identity.IsAuthenticated)
        {
            return this.RedirectToAction("Index", "Home");
        }

        if (!this.TryAuthorizeSetup(subscriptionId, out _))
        {
            return this.SetupAccessDenied();
        }

        if (this.TermsGateBlocks(subscriptionId, out var termsBlocked))
        {
            return termsBlocked;
        }

        var site = this.siteRepo.Get(siteId);
        if (site == null || site.AmpSubscriptionId != subscriptionId)
        {
            this.TempData["FlashMessage"] = "Site not found.";
            this.TempData["FlashIsError"] = true;
            return this.RedirectToAction(nameof(Index), new { subscriptionId });
        }

        var siteUrl = site.SharePointSiteUrl;

        // Only touch Graph when the runtime app actually holds a grant. A Pending/Failed
        // enrollment that was never granted has nothing to revoke, so we skip the token
        // acquisition entirely (and therefore never force an interactive prompt just to
        // delete a never-granted row).
        if (!string.IsNullOrWhiteSpace(site.PermissionId) && !string.IsNullOrWhiteSpace(site.GraphSiteId))
        {
            string token;
            try
            {
                token = await this.tokenAcquisition
                    .GetAccessTokenForUserAsync(SitePermissionScopes)
                    .ConfigureAwait(false);
            }
            catch (MicrosoftIdentityWebChallengeUserException)
            {
                throw;
            }

            try
            {
                await this.sitePermissionService.RevokeAsync(site, token, ct).ConfigureAwait(false);
            }
            catch (MicrosoftIdentityWebChallengeUserException)
            {
                throw;
            }
            catch (Exception ex)
            {
                this.logger.LogError(HttpUtility.HtmlEncode(
                    $"Setup site revoke failed: subscription={subscriptionId} site={siteId} {siteUrl}: {ex.Message}"));
                this.TempData["FlashMessage"] = $"Couldn't remove the app's permission on '{siteUrl}'. Nothing was deleted; please try again.";
                this.TempData["FlashIsError"] = true;
                return this.RedirectToAction(nameof(Index), new { subscriptionId });
            }
        }

        this.siteRepo.Remove(siteId);

        this.logger.Info(HttpUtility.HtmlEncode(
            $"Setup site removed: {subscriptionId} {siteUrl} by {this.CurrentUserEmailAddress}"));
        this.TempData["FlashMessage"] = $"Site '{siteUrl}' removed.";
        return this.RedirectToAction(nameof(Index), new { subscriptionId });
    }

    [HttpPost("/Setup/{subscriptionId:guid}/Sites/{siteId:int}/Grant")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> GrantSiteAccess(Guid subscriptionId, int siteId, CancellationToken ct)
        => this.RunTransitionOrChallengeAsync(subscriptionId, siteId, SiteTransition.Grant, ct);

    [HttpPost("/Setup/{subscriptionId:guid}/Sites/{siteId:int}/SwitchToRead")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> SwitchSiteToRead(Guid subscriptionId, int siteId, CancellationToken ct)
        => this.RunTransitionOrChallengeAsync(subscriptionId, siteId, SiteTransition.SwitchToRead, ct);

    [HttpPost("/Setup/{subscriptionId:guid}/Sites/{siteId:int}/SwitchToManage")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> SwitchSiteToManage(Guid subscriptionId, int siteId, CancellationToken ct)
        => this.RunTransitionOrChallengeAsync(subscriptionId, siteId, SiteTransition.SwitchToManage, ct);

    private enum SiteTransition { Grant, SwitchToRead, SwitchToManage }

    /// <summary>
    /// POST entry-point wrapper for the three site role transitions. Runs the transition;
    /// if acquiring the delegated Graph token requires interactive sign-in (the user's
    /// token isn't in cache -- e.g. after an app recycle, a new session, or because
    /// Sites.FullControl.All was never delegated-consented), Microsoft.Identity.Web throws
    /// <see cref="MicrosoftIdentityWebChallengeUserException"/>. A POST route can't be the
    /// post-sign-in redirect target (the return leg from the identity provider is always a
    /// GET), so we hand off to the GET <see cref="ResumeSiteTransition"/> action, which is
    /// decorated with [AuthorizeForScopes] and drives the interactive consent.
    /// </summary>
    private async Task<IActionResult> RunTransitionOrChallengeAsync(Guid subscriptionId, int siteId, SiteTransition transition, CancellationToken ct)
    {
        try
        {
            var result = await this.TransitionSiteRoleAsync(subscriptionId, siteId, transition, ct).ConfigureAwait(false);
            return await this.FinishInlineAsync(subscriptionId, result, ct).ConfigureAwait(false);
        }
        catch (MicrosoftIdentityWebChallengeUserException)
        {
            var resume = this.RedirectToAction(nameof(ResumeSiteTransition), new { subscriptionId, siteId, transition = transition.ToString() });
            return this.IsAjaxRequest() ? this.InlineRedirectJson(resume) : resume;
        }
    }

    /// <summary>
    /// Post-interactive-consent resume target for a site role transition. Reached only via
    /// redirect from <see cref="RunTransitionOrChallengeAsync"/> when the delegated token
    /// could not be acquired silently. [AuthorizeForScopes] catches the
    /// <see cref="MicrosoftIdentityWebChallengeUserException"/> that the transition throws,
    /// performs the interactive sign-in for Sites.FullControl.All, and redirects the user
    /// back here -- by which point the delegated token is cached and the transition runs to
    /// completion. Access is still gated by the purchaser-email ownership check inside the
    /// transition, so the GET (no antiforgery token) cannot grant access to an arbitrary site.
    /// </summary>
    [HttpGet("/Setup/{subscriptionId:guid}/Sites/{siteId:int}/Resume")]
    [AuthorizeForScopes(Scopes = new[] { "https://graph.microsoft.com/Sites.FullControl.All" })]
    public Task<IActionResult> ResumeSiteTransition(Guid subscriptionId, int siteId, string transition, CancellationToken ct)
    {
        if (!Enum.TryParse<SiteTransition>(transition, ignoreCase: true, out var parsed))
        {
            return Task.FromResult<IActionResult>(this.RedirectToAction(nameof(Index), new { subscriptionId }));
        }

        return this.TransitionSiteRoleAsync(subscriptionId, siteId, parsed, ct);
    }

    /// <summary>
    /// Common path for Grant / SwitchToRead / SwitchToManage. Acquires a Graph access
    /// token for the runtime app in the customer's tenant, calls
    /// <see cref="ISitePermissionService"/> to perform the per-site Graph operation,
    /// and only on success updates the local SubscriptionSite row.
    /// </summary>
    private async Task<IActionResult> TransitionSiteRoleAsync(Guid subscriptionId, int siteId, SiteTransition transition, CancellationToken ct)
    {
        if (!this.User.Identity.IsAuthenticated)
        {
            return this.RedirectToAction("Index", "Home");
        }

        if (!this.TryAuthorizeSetup(subscriptionId, out _))
        {
            return this.SetupAccessDenied();
        }

        if (this.TermsGateBlocks(subscriptionId, out var termsBlocked))
        {
            return termsBlocked;
        }

        var site = this.siteRepo.Get(siteId);
        if (site == null || site.AmpSubscriptionId != subscriptionId)
        {
            this.TempData["FlashMessage"] = "Site not found.";
            this.TempData["FlashIsError"] = true;
            return this.RedirectToAction(nameof(Index), new { subscriptionId });
        }

        try
        {
            // Delegated Graph token in the signed-in user's tenant. Microsoft.Identity.Web
            // caches the token from sign-in and silently refreshes when needed. If it can't
            // be acquired silently (cache empty after an app recycle / new session, or
            // Sites.FullControl.All not yet delegated-consented), this throws
            // MicrosoftIdentityWebChallengeUserException. That case is caught below and
            // re-thrown unchanged so the caller can drive an interactive consent prompt --
            // we must NOT mark the site row Failed for it, because the Graph state is fine;
            // it's the user's token that needs refreshing.
            var token = await this.tokenAcquisition
                .GetAccessTokenForUserAsync(SitePermissionScopes)
                .ConfigureAwait(false);

            var now = DateTime.UtcNow;

            switch (transition)
            {
                case SiteTransition.Grant:
                    // First-time grant: resolve the site URL to a Graph site id if we don't
                    // have one yet, then create the per-site permission at Manage.
                    if (string.IsNullOrWhiteSpace(site.GraphSiteId))
                    {
                        site.GraphSiteId = await this.sitePermissionService
                            .ResolveGraphSiteIdAsync(site.SharePointSiteUrl, token, ct)
                            .ConfigureAwait(false);
                    }
                    var grant = await this.sitePermissionService
                        .GrantManageAsync(site.GraphSiteId, token, ct)
                        .ConfigureAwait(false);
                    site.PermissionId = grant.PermissionId;
                    site.CurrentRole = "manage";
                    site.Status = "Granted";
                    site.GrantedUtc = now;
                    site.GrantedByUpn = this.CurrentUserEmailAddress;
                    site.FailureReason = null;
                    break;

                case SiteTransition.SwitchToRead:
                    await this.sitePermissionService.DowngradeToReadAsync(site, token, ct).ConfigureAwait(false);
                    site.CurrentRole = "read";
                    site.DowngradedUtc = now;
                    site.FailureReason = null;
                    break;

                case SiteTransition.SwitchToManage:
                    await this.sitePermissionService.ReelevateToManageAsync(site, token, ct).ConfigureAwait(false);
                    site.CurrentRole = "manage";
                    site.GrantedUtc = now;
                    site.GrantedByUpn = this.CurrentUserEmailAddress;
                    site.FailureReason = null;
                    break;
            }

            site.ModifiedUtc = now;
            this.siteRepo.Save(site);

            this.logger.Info(HttpUtility.HtmlEncode(
                $"Setup site role transition: subscription={subscriptionId} site={siteId} transition={transition} by={this.CurrentUserEmailAddress}"));

            this.TempData["FlashMessage"] = transition == SiteTransition.SwitchToRead
                ? $"Site '{site.SharePointSiteUrl}' is now set to Read."
                : $"Site '{site.SharePointSiteUrl}' is now set to Manage.";
        }
        catch (MicrosoftIdentityWebChallengeUserException)
        {
            // The delegated token needs an interactive sign-in. Propagate so the POST
            // wrapper / [AuthorizeForScopes] resume action can prompt the user. The Graph
            // state is unchanged, so leave the site row as-is (do NOT mark it Failed).
            throw;
        }
        catch (Exception ex)
        {
            // Persist the failure to the row so the UI can show it; do NOT flip CurrentRole
            // since the underlying Graph state didn't change.
            site.Status = "Failed";
            site.FailureReason = ex.Message.Length > 2000 ? ex.Message.Substring(0, 2000) : ex.Message;
            site.ModifiedUtc = DateTime.UtcNow;
            this.siteRepo.Save(site);

            this.logger.LogError(HttpUtility.HtmlEncode(
                $"Setup site transition failed: subscription={subscriptionId} site={siteId} transition={transition}: {ex.Message}"));

            this.TempData["FlashMessage"] = $"Could not change permission on '{site.SharePointSiteUrl}'. See the site row for details.";
            this.TempData["FlashIsError"] = true;
        }

        return this.RedirectToAction(nameof(Index), new { subscriptionId });
    }
}
