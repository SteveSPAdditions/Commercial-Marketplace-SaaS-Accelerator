// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Marketplace.SaaS.Accelerator.DataAccess.Contracts;
using Marketplace.SaaS.Accelerator.DataAccess.Entities;
using Marketplace.SaaS.Accelerator.Services.Configurations;
using Marketplace.SaaS.Accelerator.Services.Contracts;
using Marketplace.SaaS.Accelerator.Services.Exceptions;
using Marketplace.SaaS.Accelerator.Services.Models;
using Marketplace.SaaS.Accelerator.Services.Services;
using Marketplace.SaaS.Accelerator.Services.StatusHandlers;
using Marketplace.SaaS.Accelerator.Services.Utilities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Marketplace.SaaS.Accelerator.CustomerSite.Controllers;

/// <summary>Home Controller.</summary>
/// <seealso cref="BaseController"/>
/// <remarks>
/// Every action needs a signed-in customer except the landing page and the error page. Without
/// this, a lapsed sign-in cookie (60 minutes, sliding) on a GET such as ViewSubscription fell
/// through the <c>IsAuthenticated</c> guard and rendered the landing view with a default model:
/// an all-zero subscription id, status PendingFulfillmentStart and a Subscribe button. The
/// challenge now sends the customer to sign in and back to the page they asked for.
/// </remarks>
[Authorize]
public class HomeController : BaseController
{
    /// <summary>
    /// Defines the  API Client.
    /// </summary>
    private readonly IFulfillmentApiService apiService;

    /// <summary>
    /// The subscription repository..
    /// </summary>
    private readonly ISubscriptionsRepository subscriptionRepository;

    /// <summary>
    /// The subscription logs repository.
    /// </summary>
    private readonly ISubscriptionLogRepository subscriptionLogRepository;

    /// <summary>
    /// The application log repository..
    /// </summary>
    private readonly IApplicationLogRepository applicationLogRepository;

    /// <summary>
    /// The plan repository.
    /// </summary>
    private readonly IPlansRepository planRepository;

    /// <summary>
    /// The plan repository.
    /// </summary>
    private readonly IOffersRepository offersRepository;

    /// <summary>
    /// The user repository.
    /// </summary>
    private readonly IUsersRepository userRepository;

    private readonly SaaSClientLogger<HomeController> logger;

    private readonly IApplicationConfigRepository applicationConfigRepository;

    private readonly IEmailTemplateRepository emailTemplateRepository;

    private readonly IPlanEventsMappingRepository planEventsMappingRepository;

    private readonly IOfferAttributesRepository offerAttributesRepository;

    private readonly IEventsRepository eventsRepository;

    private readonly IEmailService emailService;

    private readonly ISubscriptionStatusHandler pendingFulfillmentStatusHandlers;

    private readonly ISubscriptionStatusHandler pendingActivationStatusHandlers;

    private readonly ISubscriptionStatusHandler unsubscribeStatusHandlers;

    private readonly NotificationStatusHandler notificationStatusHandlers;

    private readonly IAzureRegionService azureRegionService;

    private readonly ApplicationConfigService applicationConfigService;

    private readonly ILoggerFactory loggerFactory;

    private readonly IWebNotificationService _webNotificationService;

    private readonly SaaSApiClientConfiguration saaSApiClientConfiguration;

    private readonly ISetupStatusService setupStatusService;

    private SubscriptionService subscriptionService = null;

    private ApplicationLogService applicationLogService = null;

    private PlanService planService = null;

    /// <summary>
    /// The user service.
    /// </summary>
    private UserService userService;

    /// <summary>
    /// Initializes a new instance of the <see cref="HomeController" /> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    /// <param name="apiClient">The API Client<see cref="IFulfilmentApiClient" />.</param>
    /// <param name="subscriptionRepo">The subscription repository.</param>
    /// <param name="planRepository">The plan repository.</param>
    /// <param name="userRepository">The user repository.</param>
    /// <param name="applicationLogRepository">The application log repository.</param>
    /// <param name="subscriptionLogsRepo">The subscription logs repository.</param>
    /// <param name="applicationConfigRepository">The application configuration repository.</param>
    /// <param name="emailTemplateRepository">The email template repository.</param>
    /// <param name="offersRepository">The offers repository.</param>
    /// <param name="planEventsMappingRepository">The plan events mapping repository.</param>
    /// <param name="offerAttributesRepository">The offer attributes repository.</param>
    /// <param name="eventsRepository">The events repository.</param>
    /// <param name="cloudConfigs">The cloud configs.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="emailService">The email service.</param>
    public HomeController(
        SaaSClientLogger<HomeController> logger,
        IFulfillmentApiService apiService,
        ISubscriptionsRepository subscriptionRepo,
        IPlansRepository planRepository,
        IUsersRepository userRepository,
        IApplicationLogRepository applicationLogRepository,
        ISubscriptionLogRepository subscriptionLogsRepo,
        IApplicationConfigRepository applicationConfigRepository,
        IEmailTemplateRepository emailTemplateRepository,
        IOffersRepository offersRepository,
        IPlanEventsMappingRepository planEventsMappingRepository,
        IOfferAttributesRepository offerAttributesRepository,
        IEventsRepository eventsRepository,
        ILoggerFactory loggerFactory,
        IEmailService emailService,
        IWebNotificationService webNotificationService,
        IAppVersionService appVersionService,
        SaaSApiClientConfiguration saaSApiClientConfiguration,
        ISetupStatusService setupStatusService,
        ISubscriptionSignalService subscriptionSignalService,
        ISetupCarryOverService setupCarryOverService,
        IAzureRegionService azureRegionService) : base(appVersionService)
    {
        this.saaSApiClientConfiguration = saaSApiClientConfiguration;
        this.azureRegionService = azureRegionService;
        this.setupStatusService = setupStatusService;
        this.apiService = apiService;
        this.subscriptionRepository = subscriptionRepo;
        this.subscriptionLogRepository = subscriptionLogsRepo;
        this.applicationLogRepository = applicationLogRepository;
        this.planRepository = planRepository;
        this.userRepository = userRepository;
        this.userService = new UserService(this.userRepository);
        this.subscriptionService = new SubscriptionService(this.subscriptionRepository, this.planRepository);
        this.applicationLogService = new ApplicationLogService(this.applicationLogRepository);
        this.applicationConfigRepository = applicationConfigRepository;
        this.applicationConfigService = new ApplicationConfigService(this.applicationConfigRepository);
        this.emailTemplateRepository = emailTemplateRepository;
        this.planEventsMappingRepository = planEventsMappingRepository;
        this.offerAttributesRepository = offerAttributesRepository;
        this.logger = logger;
        this.offersRepository = offersRepository;
        this.planService = new PlanService(this.planRepository, this.offerAttributesRepository, this.offersRepository);
        this.eventsRepository = eventsRepository;
        this.emailService = emailService;
        this.loggerFactory = loggerFactory;
        this._webNotificationService = webNotificationService;

        this.pendingActivationStatusHandlers = new PendingActivationStatusHandler(
            apiService,
            subscriptionRepo,
            subscriptionLogsRepo,
            planRepository,
            userRepository,
            loggerFactory.CreateLogger<PendingActivationStatusHandler>(),
            subscriptionSignalService,
            setupCarryOverService);

        this.pendingFulfillmentStatusHandlers = new PendingFulfillmentStatusHandler(
            apiService,
            applicationConfigRepository,
            subscriptionRepo,
            subscriptionLogsRepo,
            planRepository,
            userRepository,
            this.loggerFactory.CreateLogger<PendingFulfillmentStatusHandler>());

        this.notificationStatusHandlers = new NotificationStatusHandler(
            apiService,
            planRepository,
            applicationConfigRepository,
            emailTemplateRepository,
            planEventsMappingRepository,
            offerAttributesRepository,
            eventsRepository,
            subscriptionRepo,
            userRepository,
            offersRepository,
            emailService,
            this.loggerFactory.CreateLogger<NotificationStatusHandler>());

        this.unsubscribeStatusHandlers = new UnsubscribeStatusHandler(
            apiService,
            subscriptionRepo,
            subscriptionLogsRepo,
            planRepository,
            userRepository,
            this.loggerFactory.CreateLogger<UnsubscribeStatusHandler>(),
            subscriptionSignalService);
    }

    /// <summary>
    /// Get All Subscription List for Current Logged in User.
    /// </summary>
    /// <param name="token">The MS Token<see cref="string" />..</param>
    /// <returns>
    /// The <see cref="IActionResult" />.
    /// </returns>
    [AllowAnonymous]
    public async Task<IActionResult> Index(string token = null)
    {
        try
        {
            this.logger.Info(HttpUtility.HtmlEncode($"Landing page with token {token}"));
            SubscriptionResult subscriptionDetail = new SubscriptionResult();
            SubscriptionResultExtension subscriptionExtension = new SubscriptionResultExtension();

            this.applicationConfigService.SaveFileToDisk("LogoFile", "contoso-sales.png");
            this.applicationConfigService.SaveFileToDisk("FaviconFile", "favicon.ico");

            if (this.User.Identity.IsAuthenticated)
            {
                var userId = this.userService.AddUser(this.GetCurrentUserDetail());
                var currentUserId = this.userService.GetUserIdFromEmailAddress(this.CurrentUserEmailAddress);
                this.subscriptionService = new SubscriptionService(this.subscriptionRepository, this.planRepository, userId);
                this.logger.Info("User authenticated successfully");
                if (!string.IsNullOrEmpty(token))
                {
                    this.TempData["ShowWelcomeScreen"] = null;
                    token = token.Replace(' ', '+');

                    ResolvedSubscriptionResult newSubscription;
                    try
                    {
                        newSubscription = await this.apiService.ResolveAsync(token).ConfigureAwait(false);
                    }
                    catch (MarketplaceException resolveEx)
                    {
                        // The marketplace token carried in from the Azure Portal "Product and Plan
                        // details" page is short-lived/single-use. When the customer leaves that page
                        // open and reuses it to enter the portal, the token has expired and the
                        // Marketplace Resolve API returns 400 ("Invalid token. Token is expired.").
                        // Show a clear, actionable page instead of the generic "Error 500" view.
                        this.logger.LogError($"Could not resolve the marketplace token (it has most likely expired). Message:{resolveEx.Message} :: {resolveEx.InnerException}");
                        return this.View("SessionExpired");
                    }
                    if (newSubscription != null && newSubscription.SubscriptionId != default)
                    {
                        Offers offers = new Offers()
                        {
                            OfferId = newSubscription.OfferId,
                            OfferName = newSubscription.OfferId,
                            UserId = currentUserId,
                            CreateDate = DateTime.Now,
                            OfferGuid = Guid.NewGuid(),
                        };
                        Guid newOfferId = this.offersRepository.Add(offers);

                        var subscriptionPlanDetail = await this.apiService.GetAllPlansForSubscriptionAsync(newSubscription.SubscriptionId).ConfigureAwait(false);
                        subscriptionPlanDetail.ForEach(x =>
                        {
                            x.OfferId = newOfferId;
                            x.PlanGUID = Guid.NewGuid();
                        });
                        this.subscriptionService.AddUpdateAllPlanDetailsForSubscription(subscriptionPlanDetail);

                        var currentPlan = this.planRepository.GetById(newSubscription.PlanId);
                        var subscriptionData = await this.apiService.GetSubscriptionByIdAsync(newSubscription.SubscriptionId).ConfigureAwait(false);

                        // Captured BEFORE the save below: Save() copies Marketplace's status over the
                        // local one, and Marketplace still says PendingFulfillmentStart for a subscription
                        // we parked in PendingActivation for the publisher. Without this, every return
                        // visit by a held customer would re-park it and email the publisher again.
                        var wasHeldForPublisher = string.Equals(
                            this.subscriptionRepository.GetById(newSubscription.SubscriptionId, true)?.SubscriptionStatus,
                            SubscriptionStatusEnumExtension.PendingActivation.ToString(),
                            StringComparison.Ordinal);

                        var subscribeId = this.subscriptionService.AddOrUpdatePartnerSubscriptions(subscriptionData);
                        if (subscribeId > 0 && subscriptionData.SaasSubscriptionStatus == SubscriptionStatusEnum.PendingFulfillmentStart)
                        {
                            SubscriptionAuditLogs auditLog = new SubscriptionAuditLogs()
                            {
                                Attribute = Convert.ToString(SubscriptionLogAttributes.Status),
                                SubscriptionId = subscribeId,
                                NewValue = SubscriptionStatusEnum.PendingFulfillmentStart.ToString(),
                                OldValue = "None",
                                CreateBy = currentUserId,
                                CreateDate = DateTime.Now,
                            };
                            this.subscriptionLogRepository.Save(auditLog);
                        }

                        subscriptionExtension = this.subscriptionService.GetSubscriptionsBySubscriptionId(newSubscription.SubscriptionId, true);
                        subscriptionExtension.ShowWelcomeScreen = false;
                        subscriptionExtension.CustomerEmailAddress = this.CurrentUserEmailAddress;
                        subscriptionExtension.CustomerName = this.CurrentUserName;
                        subscriptionExtension.SubscriptionParameters = this.subscriptionService.GetSubscriptionsParametersById(newSubscription.SubscriptionId, currentPlan.PlanGuid);
                        subscriptionExtension.IsAutomaticProvisioningSupported = Convert.ToBoolean(this.applicationConfigRepository.GetValueByName("IsAutomaticProvisioningSupported"));
                        subscriptionExtension.AcceptSubscriptionUpdates = Convert.ToBoolean(this.applicationConfigRepository.GetValueByName("AcceptSubscriptionUpdates"));

                        // Existing-ZoHo-customer detection, BEFORE anything can activate. Runs for every
                        // subscription still awaiting fulfillment (auto-provisioning on or off) so the
                        // flag is in place for the hold below, the Activate button and the Setup banner.
                        var zoHoDetection = ZoHoDetection.NotRun;
                        if (subscriptionExtension.SubscriptionStatus == SubscriptionStatusEnumExtension.PendingFulfillmentStart)
                        {
                            zoHoDetection = await this.DetectExistingZoHoCustomerAsync(newSubscription.SubscriptionId, subscriptionData.Purchaser?.TenantId).ConfigureAwait(false);
                        }

                        // Self-service auto-activation: when the freshly-resolved subscription still
                        // needs fulfillment and the offer supports automatic provisioning, activate it
                        // on entry (no manual Activate click) and route the customer straight to Setup.
                        // Already-active subscriptions fall through to the subscriptions-list redirect below.
                        //
                        // Unless ActivationHoldPolicy holds it for the publisher: an existing ZoHo
                        // customer (migration runbook first), a private-offer plan (the admin portal
                        // captures the metered user threshold N -- auto-activating would bill the full
                        // headcount with no threshold) or a repeat free trial. A held subscription is
                        // parked in PendingActivation (which also hides the customer's Activate button)
                        // and the publisher is emailed WITH the reason.
                        if (subscriptionExtension.SubscriptionStatus == SubscriptionStatusEnumExtension.PendingFulfillmentStart
                            && subscriptionExtension.IsAutomaticProvisioningSupported)
                        {
                            var hold = this.EvaluateActivationHold(newSubscription.SubscriptionId, subscriptionExtension.PlanId, subscriptionData, zoHoDetection.AlreadyMarketplace);
                            if (!hold.IsHeld)
                            {
                                return await this.AutoActivateSubscriptionAsync(
                                    newSubscription.SubscriptionId,
                                    currentUserId,
                                    subscriptionExtension.SubscriptionParameters);
                            }

                            // Already parked on an earlier visit (e.g. as a private plan) but ZoHo only detected
                            // now: the publisher was never told it is a ZoHo tenant, so send the ZoHo hold
                            // email this once. Later visits find the flag already set (LAND-7: no resend).
                            if (wasHeldForPublisher && !zoHoDetection.NewlyFlagged)
                            {
                                // Already parked on an earlier visit and the publisher already told:
                                // restore the hold the save above reverted, and just remind the customer.
                                this.subscriptionRepository.UpdateStatusForSubscription(
                                    newSubscription.SubscriptionId, SubscriptionStatusEnumExtension.PendingActivation.ToString(), true);
                                this.TempData["FlashMessage"] = hold.CustomerMessage;
                                this.TempData["FlashIsError"] = false;
                            }
                            else
                            {
                                await this.HoldForPublisherAsync(newSubscription.SubscriptionId, subscriptionData.Purchaser?.TenantId, hold).ConfigureAwait(false);
                            }
                        }
                    }
                }
                else
                {
                    this.TempData["ShowWelcomeScreen"] = "True";
                    subscriptionExtension.ShowWelcomeScreen = true;
                    return this.View(subscriptionExtension);
                }
            }
            else
            {
                if (!string.IsNullOrEmpty(token))
                {
                    return this.Challenge(
                        new AuthenticationProperties
                        {
                            RedirectUri = "/?token=" + token,
                        }, OpenIdConnectDefaults.AuthenticationScheme);
                }
                else
                {
                    this.TempData["ShowWelcomeScreen"] = "True";
                    subscriptionExtension.ShowWelcomeScreen = true;
                    return this.View(subscriptionExtension);
                }
            }

            // On entering the portal via a marketplace token, land the customer on their full
            // subscriptions list rather than the single resolved-subscription details page.
            return this.RedirectToAction(nameof(this.Subscriptions));
        }
        catch (Exception ex)
        {
            this.logger.Error($"Unhandled error in HomeController: {ex.Message}", ex);
            return this.View("Error", ex);
        }
    }

    /// <summary>
    /// Performs self-service activation for a freshly-resolved subscription that supports
    /// automatic provisioning, then routes the customer to the Setup wizard (when
    /// <c>RedirectActivateToSetup</c> is configured) or the subscriptions list. Mirrors the
    /// automatic-provisioning branch of <see cref="SubscriptionOperationAsync"/> for the
    /// portal-entry path, where no manual Activate click occurs.
    /// </summary>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <param name="currentUserId">The current user identifier, used for audit logging.</param>
    /// <param name="subscriptionParameters">Subscription parameters to forward on the web notification.</param>
    /// <returns>The <see cref="IActionResult" />.</returns>
    private async Task<IActionResult> AutoActivateSubscriptionAsync(Guid subscriptionId, int currentUserId, List<SubscriptionParametersModel> subscriptionParameters)
    {
        try
        {
            this.logger.Info(HttpUtility.HtmlEncode($"Auto-activating subscription on portal entry: SubscriptionId: {subscriptionId}"));
            var oldValue = this.subscriptionService.GetPartnerSubscription(this.CurrentUserEmailAddress, subscriptionId, true).FirstOrDefault();
            if (oldValue != null && oldValue.SubscriptionStatus.ToString() != SubscriptionStatusEnumExtension.PendingActivation.ToString())
            {
                this.subscriptionService.UpdateStateOfSubscription(subscriptionId, SubscriptionStatusEnumExtension.PendingActivation.ToString(), true);
                SubscriptionAuditLogs auditLog = new SubscriptionAuditLogs()
                {
                    Attribute = Convert.ToString(SubscriptionLogAttributes.Status),
                    SubscriptionId = oldValue.SubscribeId,
                    NewValue = SubscriptionStatusEnumExtension.PendingActivation.ToString(),
                    OldValue = oldValue.SubscriptionStatus.ToString(),
                    CreateBy = currentUserId,
                    CreateDate = DateTime.Now,
                };
                this.subscriptionLogRepository.Save(auditLog);
            }

            this.pendingActivationStatusHandlers.Process(subscriptionId);
            await _webNotificationService.PushExternalWebNotificationAsync(subscriptionId, subscriptionParameters);
            this.notificationStatusHandlers.Process(subscriptionId);
        }
        catch (Exception ex)
        {
            // Activation itself commits its own status (PendingActivationStatusHandler has its own
            // try/catch), so by this point the subscription is already activated. The web + email
            // notifications are best-effort -- a failure here (e.g. missing Events/PlanEventsMapping
            // seed data after a DB clear, or unconfigured SMTP) must NOT blank the customer's landing.
            // Log WITH the exception (so it lands in the App Insights exceptions table with a stack)
            // and continue to Setup.
            this.logger.Error($"Auto-activation post-steps failed for subscription {subscriptionId} (non-fatal; activation already applied): {ex.Message}", ex);
        }

        if (this.saaSApiClientConfiguration?.RedirectActivateToSetup == true)
        {
            return this.RedirectToAction("Index", "Setup", new { subscriptionId });
        }

        return this.RedirectToAction(nameof(this.Subscriptions));
    }

    /// <summary>
    /// Overall budget for the ZoHo check. The region service tries each regional Function1 in turn
    /// (15 s HttpClient timeout each) and moves on past a slow or failing region.
    /// </summary>
    private static readonly TimeSpan ZoHoDetectionBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Asks Function1 whether the purchaser tenant already runs Read and Understood under ZoHo
    /// billing and, if so, records it on the subscription (set-once) so the hold, the Activate button
    /// and the Setup banner all see it -- including after Setup's region step has flipped the
    /// tenant's provider to MarketplaceSaaS and the lookup can no longer tell. Fails OPEN: a lookup
    /// that errors or times out is logged and treated as "not detected" rather than blocking the
    /// customer's landing (Setup re-checks while the provider is still ZoHo).
    /// </summary>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <param name="purchaserTenantId">The purchaser tenant id (the tenant Setup provisions).</param>
    /// <returns>Whether this call newly set the flag, and (when it ran) whether TenantRegions already shows MarketplaceSaaS.</returns>
    private async Task<ZoHoDetection> DetectExistingZoHoCustomerAsync(Guid subscriptionId, Guid? purchaserTenantId)
    {
        if (purchaserTenantId is not Guid tenantId || tenantId == Guid.Empty)
        {
            this.logger.Warn(HttpUtility.HtmlEncode($"ZoHo customer check skipped for subscription {subscriptionId}: no purchaser tenant id."));
            return ZoHoDetection.NotRun;
        }

        if (this.subscriptionRepository.GetById(subscriptionId, true)?.ZoHoMigrationDetectedUtc.HasValue == true)
        {
            return ZoHoDetection.NotRun; // Set-once: already known, no need for another region lookup.
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(this.HttpContext?.RequestAborted ?? CancellationToken.None);
        budget.CancelAfter(ZoHoDetectionBudget);
        try
        {
            var lookup = await this.azureRegionService.GetTenantRegionAsync(tenantId, budget.Token).ConfigureAwait(false);
            if (!ZoHoTenantGuard.IsExistingZoHoCustomer(lookup))
            {
                if (lookup?.IsFallback == true)
                {
                    this.logger.Warn(HttpUtility.HtmlEncode(
                        $"ZoHo customer check could not run for subscription {subscriptionId} (tenant {tenantId}): {lookup.Error}. Treated as not detected."));
                }

                return ZoHoDetection.NotRun;
            }

            var alreadyMarketplace = ZoHoTenantGuard.IsAlreadyMarketplace(lookup);
            if (this.subscriptionRepository.MarkZoHoMigrationDetected(subscriptionId, DateTime.UtcNow))
            {
                this.logger.Warn(HttpUtility.HtmlEncode(
                    $"Existing ZoHo customer detected: subscription {subscriptionId}, tenant {tenantId}, R&U region {lookup.AzRegion}."));
                await this.applicationLogService.AddApplicationLog(
                    $"Subscription {subscriptionId}: purchaser tenant {tenantId} has, or has had, a ZoHo-billed Read and Understood plan (region {lookup.AzRegion}). Follow the ZoHo -> Marketplace migration runbook before activating.").ConfigureAwait(false);
                return new ZoHoDetection(true, alreadyMarketplace);
            }

            return new ZoHoDetection(false, alreadyMarketplace);
        }
        catch (OperationCanceledException) when (this.HttpContext?.RequestAborted.IsCancellationRequested == true)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Includes the budget timeout. Non-fatal: the landing must survive a slow or down AzRSvc.
            this.logger.Error($"ZoHo customer check failed for subscription {subscriptionId} (tenant {tenantId}); treated as not detected: {ex.Message}", ex);
            return ZoHoDetection.NotRun;
        }
    }

    /// <summary>The result of <see cref="DetectExistingZoHoCustomerAsync"/>.</summary>
    /// <param name="NewlyFlagged">True when this call set the subscription's ZoHo flag for the first time.</param>
    /// <param name="AlreadyMarketplace">Whether TenantRegions already shows MarketplaceSaaS (null = not known).</param>
    private readonly record struct ZoHoDetection(bool NewlyFlagged, bool? AlreadyMarketplace)
    {
        public static ZoHoDetection NotRun => new(false, null);
    }

    /// <summary>
    /// Decides whether self-service activation is held for the publisher (see <see cref="ActivationHoldPolicy"/>).
    /// Shared by portal-entry auto-activation and the customer's Activate button.
    /// </summary>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <param name="planId">The plan id.</param>
    /// <param name="trialCheckSubscription">The subscription with purchaser and trial flag populated, for the repeat-trial check.</param>
    /// <param name="zoHoTenantAlreadyMarketplace">For a ZoHo hold: whether TenantRegions already shows MarketplaceSaaS (null = not known).</param>
    private ActivationHold EvaluateActivationHold(Guid subscriptionId, string planId, SubscriptionResult trialCheckSubscription, bool? zoHoTenantAlreadyMarketplace = null)
    {
        var existingZoHoCustomer = this.subscriptionRepository.GetById(subscriptionId, true)?.ZoHoMigrationDetectedUtc.HasValue == true;
        return ActivationHoldPolicy.Evaluate(
            existingZoHoCustomer,
            MeteredPlanGuard.IsPublicPlan(planId, this.saaSApiClientConfiguration?.PublicPlanIds),
            planId,
            this.IsRepeatFreeTrial(trialCheckSubscription),
            zoHoTenantAlreadyMarketplace);
    }

    /// <summary>
    /// Parks a held subscription in PendingActivation for the publisher, emails the publisher with
    /// the hold reason (always, regardless of IsEmailEnabledForPendingActivation) and tells the customer.
    /// Notification is best-effort: the customer's landing must survive notification failures.
    /// </summary>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <param name="purchaserTenantId">The purchaser tenant id (for the log).</param>
    /// <param name="hold">The activation hold.</param>
    private async Task HoldForPublisherAsync(Guid subscriptionId, Guid? purchaserTenantId, ActivationHold hold)
    {
        this.logger.Info(HttpUtility.HtmlEncode($"Holding subscription {subscriptionId} for manual publisher activation ({hold.Kind}). PurchaserTenantId: {purchaserTenantId}"));
        await this.applicationLogService.AddApplicationLog(
            $"Auto-activation held for subscription {subscriptionId} (purchaser tenant {purchaserTenantId}): {hold.Kind}. {hold.PublisherReason}").ConfigureAwait(false);
        try
        {
            this.pendingFulfillmentStatusHandlers.Process(subscriptionId);
            this.notificationStatusHandlers.Process(subscriptionId, hold);
        }
        catch (Exception notifyEx)
        {
            this.logger.Error($"Activation-hold notifications failed for subscription {subscriptionId} (non-fatal): {notifyEx.Message}", notifyEx);
        }

        this.TempData["FlashMessage"] = hold.CustomerMessage;
        this.TempData["FlashIsError"] = false;
    }

    /// <summary>
    /// True when the subscription is a free trial whose purchaser has already had a free trial
    /// (any prior trial subscription, any status, any age), so auto-activation must yield to
    /// manual publisher activation (see <see cref="FreeTrialGuard"/>). One trial per purchaser,
    /// ever. Non-trial subscriptions are never blocked.
    /// </summary>
    /// <param name="subscription">The subscription being considered for auto-activation, with purchaser and trial flag populated.</param>
    /// <returns><c>true</c> when auto-activation must be blocked.</returns>
    private bool IsRepeatFreeTrial(SubscriptionResult subscription)
    {
        if (subscription?.IsFreeTrial != true)
        {
            return false;
        }

        var priorSubscriptions = this.subscriptionRepository.GetByPurchaser(
            subscription.Purchaser?.TenantId,
            subscription.Purchaser?.EmailId,
            subscription.Id);

        return FreeTrialGuard.BlocksAutoActivation(true, priorSubscriptions);
    }

    /// <summary>
    /// Subscription this instance.
    /// </summary>
    /// <returns> Subscription instance.</returns>
    public IActionResult Subscriptions(Guid? expand = null)
    {
        this.logger.Info("Home Controller / Subscriptions ");
        try
        {
            if (this.User.Identity.IsAuthenticated)
            {
                // Which subscription's inline setup panel to auto-open (e.g. after returning from an
                // OAuth consent flow that began in the list). The view lazy-loads that panel on load.
                this.ViewBag.ExpandSubscriptionId = expand;
                this.TempData["ShowWelcomeScreen"] = "True";
                SubscriptionViewModel subscriptionDetail = new SubscriptionViewModel();
                subscriptionDetail.Subscriptions = this.subscriptionService.GetPartnerSubscription(this.CurrentUserEmailAddress, default, true).ToList();
                foreach (var subscription in subscriptionDetail.Subscriptions)
                {
                    Plans planDetail = this.planRepository.GetById(subscription.PlanId);
                    subscription.IsAutomaticProvisioningSupported = Convert.ToBoolean(this.applicationConfigRepository.GetValueByName("IsAutomaticProvisioningSupported"));
                    subscription.AcceptSubscriptionUpdates = Convert.ToBoolean(this.applicationConfigRepository.GetValueByName("AcceptSubscriptionUpdates"));
                    subscription.IsPerUserPlan = planDetail.IsPerUser.HasValue ? planDetail.IsPerUser.Value : false;
                }

                subscriptionDetail.SaaSAppUrl = this.apiService.GetSaaSAppURL();

                var subscribedIds = subscriptionDetail.Subscriptions
                    .Where(s => s.SubscriptionStatus == SubscriptionStatusEnumExtension.Subscribed)
                    .Select(s => s.Id)
                    .ToList();
                subscriptionDetail.SetupStatuses = this.setupStatusService.GetStatuses(subscribedIds);

                if (this.TempData["ErrorMsg"] != null)
                {
                    subscriptionDetail.IsSuccess = false;
                    subscriptionDetail.ErrorMessage = Convert.ToString(this.TempData["ErrorMsg"]);
                }

                return this.View(subscriptionDetail);
            }
            else
            {
                return this.RedirectToAction(nameof(this.Index));
            }
        }
        catch (Exception ex)
        {
            this.logger.Error($"Unhandled error in HomeController: {ex.Message}", ex);
            return this.View("Error", ex);
        }
    }

    /// <summary>
    /// Get All Subscription List for Current Logged in User.
    /// </summary>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <returns>
    /// The <see cref="IActionResult" />.
    /// </returns>
    public IActionResult SubscriptionDetail(Guid subscriptionId)
    {
        this.logger.Info(HttpUtility.HtmlEncode($"Home Controller / SubscriptionDetail subscriptionId:{subscriptionId}"));
        try
        {
            if (this.User.Identity.IsAuthenticated)
            {
                var subscriptionDetail = this.subscriptionService.GetPartnerSubscription(this.CurrentUserEmailAddress, subscriptionId).FirstOrDefault();
                if (subscriptionDetail == null)
                {
                    this.logger.LogError($"Cannot find subscription or subscription associated to the current user");
                    return this.RedirectToAction(nameof(this.Index));
                }
                subscriptionDetail.PlanList = this.subscriptionService.GetSubscriptionPlansForOffer(subscriptionDetail.OfferId, subscriptionDetail.PlanId);

                return this.PartialView(subscriptionDetail);
            }
            else
            {
                return this.RedirectToAction(nameof(this.Index));
            }
        }
        catch (Exception ex)
        {
            this.logger.Error($"Unhandled error in HomeController: {ex.Message}", ex);
            return this.View("Error", ex);
        }
    }

    /// <summary>
    /// Gets the read-only details panel for the selected subscription (opened from the
    /// subscriptions-list Actions menu).
    /// </summary>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <returns>
    /// The <see cref="IActionResult" />.
    /// </returns>
    public IActionResult SubscriptionInfoDetail(Guid subscriptionId)
    {
        this.logger.Info(HttpUtility.HtmlEncode($"Home Controller / SubscriptionInfoDetail subscriptionId:{subscriptionId}"));
        try
        {
            if (this.User.Identity.IsAuthenticated)
            {
                var subscriptionDetail = this.subscriptionService.GetPartnerSubscription(this.CurrentUserEmailAddress, subscriptionId).FirstOrDefault();
                if (subscriptionDetail == null)
                {
                    this.logger.LogError($"Cannot find subscription or subscription associated to the current user");
                    return this.RedirectToAction(nameof(this.Index));
                }

                return this.PartialView(subscriptionDetail);
            }
            else
            {
                return this.RedirectToAction(nameof(this.Index));
            }
        }
        catch (Exception ex)
        {
            this.logger.Error($"Unhandled error in HomeController: {ex.Message}", ex);
            return this.View("Error", ex);
        }
    }

    /// <summary>
    /// Get Subscription Details for selected Subscription.
    /// </summary>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <returns>
    /// The <see cref="IActionResult" />.
    /// </returns>
    public IActionResult SubscriptionQuantityDetail(Guid subscriptionId)
    {
        this.logger.Info(HttpUtility.HtmlEncode($"Home Controller / SubscriptionQuantityDetail subscriptionId:{subscriptionId}"));
        try
        {
            if (this.User.Identity.IsAuthenticated)
            {
                var subscriptionDetail = this.subscriptionService.GetPartnerSubscription(this.CurrentUserEmailAddress, subscriptionId).FirstOrDefault();
                if (subscriptionDetail == null)
                {
                    this.logger.LogError($"Cannot find subscription or subscription associated to the current user");
                    return this.RedirectToAction(nameof(this.Index));
                }
                return this.PartialView(subscriptionDetail);
            }
            else
            {
                return this.RedirectToAction(nameof(this.Index));
            }
        }
        catch (Exception ex)
        {
            this.logger.Error($"Unhandled error in HomeController: {ex.Message}", ex);
            return this.View("Error", ex);
        }
    }

    /// <summary>
    /// Subscriptions the log detail.
    /// </summary>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <returns> Subscription log detail.</returns>
    public IActionResult SubscriptionLogDetail(Guid subscriptionId)
    {
        this.logger.Info(HttpUtility.HtmlEncode($"Home Controller / SubscriptionQuantityDetail subscriptionId:{subscriptionId}"));
        try
        {
            if (this.User.Identity.IsAuthenticated)
            {
                // Validate subscription from same customer
                var subscriptionDetail = this.subscriptionService.GetPartnerSubscription(this.CurrentUserEmailAddress, subscriptionId).FirstOrDefault();
                if(subscriptionDetail == null)
                {
                    this.logger.LogError($"Cannot find subscription or subscription associated to the current user");
                    return this.RedirectToAction(nameof(this.Index));
                }

                List<SubscriptionAuditLogs> subscriptionAudit = new List<SubscriptionAuditLogs>();
                subscriptionAudit = this.subscriptionLogRepository.GetSubscriptionBySubscriptionId(subscriptionId).ToList();
                return this.PartialView(subscriptionAudit);
            }
            else
            {
                return this.RedirectToAction(nameof(this.Index));
            }
        }
        catch (Exception ex)
        {
            this.logger.Error($"Unhandled error in HomeController: {ex.Message}", ex);
            return this.View("Error", ex);
        }
    }

    /// <summary>
    /// The Error.
    /// </summary>
    /// <returns>
    /// The <see cref="IActionResult" />.
    /// </returns>
    [AllowAnonymous]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error()
    {
        var exceptionDetail = this.HttpContext.Features.Get<IExceptionHandlerFeature>();
        return this.View(exceptionDetail?.Error);
    }

    /// <summary>
    /// Processes the message.
    /// </summary>
    /// <param name="action">The action.</param>
    /// <param name="status">The status.</param>
    /// <returns>
    /// Return View.
    /// </returns>
    public IActionResult ProcessMessage(string action, string status)
    {
        try
        {
            if (status.Equals("Activate"))
            {
                return this.PartialView();
            }
            else
            {
                return this.View();
            }
        }
        catch (Exception ex)
        {
            this.logger.LogError($"Home Controller / ActivatedMessage Exception: {ex.Message}");
            return this.View("Error", ex);
        }
    }

    /// <summary>
    /// Subscriptions the details.
    /// </summary>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="operation">The operation.</param>
    /// <returns> Subscription Detials.</returns>
    public IActionResult SubscriptionDetails(Guid subscriptionId, string planId, string operation)
    {
        this.logger.Info(HttpUtility.HtmlEncode($"Home Controller / ActivateSubscription subscriptionId:{subscriptionId} :: planId : {planId} :: operation:{operation}"));
        try
        {
            SubscriptionResultExtension subscriptionDetail = new SubscriptionResultExtension();
            if (this.User.Identity.IsAuthenticated)
            {
                var userId = this.userService.AddUser(this.GetCurrentUserDetail());
                var currentUserId = this.userService.GetUserIdFromEmailAddress(this.CurrentUserEmailAddress);
                this.subscriptionService = new SubscriptionService(this.subscriptionRepository, this.planRepository, userId);
                this.TempData["ShowWelcomeScreen"] = false;

                subscriptionDetail = this.subscriptionService.GetSubscriptionsBySubscriptionId(subscriptionId);
                var planDetails = this.planRepository.GetById(subscriptionDetail.PlanId);
                var subscriptionParmaeters = this.subscriptionService.GetSubscriptionsParametersById(subscriptionId, planDetails.PlanGuid);
                var inputParanetrs = subscriptionParmaeters.Where(s => s.Type.ToLower() == "input");
                if (inputParanetrs != null && inputParanetrs.ToList().Count() > 0)
                {
                    subscriptionDetail.SubscriptionParameters = inputParanetrs.ToList();
                }

                subscriptionDetail.CustomerEmailAddress = this.CurrentUserEmailAddress;
                subscriptionDetail.CustomerName = this.CurrentUserName;
                subscriptionDetail.IsAutomaticProvisioningSupported = Convert.ToBoolean(this.applicationConfigRepository.GetValueByName("IsAutomaticProvisioningSupported"));
            }

            return this.View("Index", subscriptionDetail);
        }
        catch (Exception ex)
        {
            this.logger.Error($"Unhandled error in HomeController: {ex.Message}", ex);
            return this.View("Error", ex);
        }
    }

    /// <summary>
    /// Subscriptions the operation.
    /// </summary>
    /// <param name="subscriptionResultExtension">The subscription result extension.</param>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="operation">The operation.</param>
    /// <returns>
    /// Subscriptions operation.
    /// </returns>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SubscriptionOperationAsync(SubscriptionResultExtension subscriptionResultExtension, Guid subscriptionId, string planId, string operation)
    {
        this.logger.Info(HttpUtility.HtmlEncode($"Home Controller / SubscriptionOperation subscriptionId:{subscriptionId} :: planId : {planId} :: operation:{operation}"));
        if (this.User.Identity.IsAuthenticated)
        {
            try
            {
                var userDetails = this.userRepository.GetPartnerDetailFromEmail(this.CurrentUserEmailAddress);

                var selfServiceActivated = false;
                var activationHold = ActivationHold.None;
                if (subscriptionId != default)
                {
                    this.logger.Info("GetPartnerSubscription");
                    var oldValue = this.subscriptionService.GetPartnerSubscription(this.CurrentUserEmailAddress, subscriptionId, true).FirstOrDefault();
                    if (oldValue == null)
                    {
                        this.logger.LogError($"Cannot find subscription or subscription associated to the current user");
                        return this.RedirectToAction(nameof(this.Index));
                    }
                    Plans planDetail = this.planRepository.GetById(oldValue.PlanId);
                    this.logger.Info("GetUserIdFromEmailAddress");
                    var currentUserId = this.userService.GetUserIdFromEmailAddress(this.CurrentUserEmailAddress);
                    if (operation == "Activate")
                    {
                        try
                        {
                            this.logger.Info(HttpUtility.HtmlEncode($"Save Subscription Parameters:  {JsonSerializer.Serialize(subscriptionResultExtension.SubscriptionParameters)}" ));
                            if (subscriptionResultExtension.SubscriptionParameters != null && subscriptionResultExtension.SubscriptionParameters.Count() > 0)
                            {
                                var inputParms = subscriptionResultExtension.SubscriptionParameters.ToList().Where(s => s.Type.ToLower() == "input");
                                if (inputParms != null)
                                {
                                    var inputParmsList = inputParms.ToList();
                                    this.subscriptionService.AddSubscriptionParameters(inputParmsList, currentUserId);
                                }
                            }

                            // Self-service activation only when ActivationHoldPolicy doesn't hold it --
                            // the same decision as the portal-entry auto-activation. Existing ZoHo
                            // customers, private plans (AdminSite metered-threshold gate) and repeat
                            // trials fall to the else branch, which parks the subscription in
                            // PendingActivation for the publisher and emails them with the reason.
                            // Normally the landing already ran this; repeat it here in case that landing
                            // was cut short before the check (set-once, so a no-op when already flagged).
                            if (oldValue.SubscriptionStatus == SubscriptionStatusEnumExtension.PendingFulfillmentStart)
                            {
                                await this.DetectExistingZoHoCustomerAsync(subscriptionId, oldValue.Purchaser?.TenantId).ConfigureAwait(false);
                            }

                            activationHold = this.EvaluateActivationHold(subscriptionId, oldValue.PlanId, oldValue);
                            selfServiceActivated = Convert.ToBoolean(this.applicationConfigRepository.GetValueByName("IsAutomaticProvisioningSupported"))
                                && !activationHold.IsHeld;
                            if (selfServiceActivated)
                            {
                                this.logger.Info(HttpUtility.HtmlEncode($"UpdateStateOfSubscription PendingActivation: SubscriptionId: {subscriptionId} "));
                                if (oldValue.SubscriptionStatus.ToString() != SubscriptionStatusEnumExtension.PendingActivation.ToString())
                                {
                                    this.subscriptionService.UpdateStateOfSubscription(subscriptionId, SubscriptionStatusEnumExtension.PendingActivation.ToString(), true);
                                    if (oldValue != null)
                                    {
                                        SubscriptionAuditLogs auditLog = new SubscriptionAuditLogs()
                                        {
                                            Attribute = Convert.ToString(SubscriptionLogAttributes.Status),
                                            SubscriptionId = oldValue.SubscribeId,
                                            NewValue = SubscriptionStatusEnumExtension.PendingActivation.ToString(),
                                            OldValue = oldValue.SubscriptionStatus.ToString(),
                                            CreateBy = currentUserId,
                                            CreateDate = DateTime.Now,
                                        };
                                        this.subscriptionLogRepository.Save(auditLog);
                                    }
                                }

                                this.pendingActivationStatusHandlers.Process(subscriptionId);
                            }
                            else
                            {
                                this.pendingFulfillmentStatusHandlers.Process(subscriptionId);
                            }
                            
                            await _webNotificationService.PushExternalWebNotificationAsync(subscriptionId, subscriptionResultExtension.SubscriptionParameters);
                        }
                        catch (MarketplaceException fex)
                        {
                            this.logger.Error(fex.Message);
                        }
                    }

                    if (operation == "Deactivate")
                    {
                        this.subscriptionService.UpdateStateOfSubscription(subscriptionId, SubscriptionStatusEnumExtension.PendingUnsubscribe.ToString(), true);
                        if (oldValue != null)
                        {
                            SubscriptionAuditLogs auditLog = new SubscriptionAuditLogs()
                            {
                                Attribute = Convert.ToString(SubscriptionLogAttributes.Status),
                                SubscriptionId = oldValue.SubscribeId,
                                NewValue = SubscriptionStatusEnumExtension.PendingUnsubscribe.ToString(),
                                OldValue = oldValue.SubscriptionStatus.ToString(),
                                CreateBy = currentUserId,
                                CreateDate = DateTime.Now,
                            };
                            this.subscriptionLogRepository.Save(auditLog);
                        }

                        this.unsubscribeStatusHandlers.Process(subscriptionId);
                    }
                }

                this.notificationStatusHandlers.Process(subscriptionId, selfServiceActivated ? null : activationHold);

                if (operation == "Activate"
                    && selfServiceActivated
                    && this.saaSApiClientConfiguration?.RedirectActivateToSetup == true)
                {
                    return this.RedirectToAction("Index", "Setup", new { subscriptionId });
                }

                if (operation == "Activate" && !selfServiceActivated)
                {
                    // Parked in PendingActivation for the publisher (existing ZoHo customer, private
                    // plan, repeat free trial, or auto-provisioning off) -- tell the customer instead
                    // of dropping them on a Setup wizard for a subscription that is not active yet.
                    this.TempData["FlashMessage"] = activationHold.IsHeld ? activationHold.CustomerMessage : ActivationHoldPolicy.GenericCustomerMessage;
                    this.TempData["FlashIsError"] = false;
                    return this.RedirectToAction(nameof(this.Subscriptions));
                }

                return this.RedirectToAction(nameof(this.ProcessMessage), new { action = operation, status = operation });
            }
            catch (Exception ex)
            {
                this.logger.LogError($"Message:{ex.Message} :: {ex.InnerException}   ");
                return this.View("Error", ex);
            }
        }
        else
        {
            return this.RedirectToAction(nameof(this.Index));
        }
    }

    /// <summary>
    /// Changes the subscription plan.
    /// </summary>
    /// <param name="subscriptionDetail">The subscription detail.</param>
    /// <returns>Changes subscription plan.</returns>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangeSubscriptionPlan(SubscriptionResult subscriptionDetail)
    {
        this.logger.Info(HttpUtility.HtmlEncode($"Home Controller / ChangeSubscriptionPlan  subscriptionDetail:{ JsonSerializer.Serialize(subscriptionDetail)}"));
        if (this.User.Identity.IsAuthenticated)
        {
            try
            {
                if (subscriptionDetail.Id != default && !string.IsNullOrEmpty(subscriptionDetail.PlanId))
                {
                    try
                    {
                        //initiate change plan
                        var currentUserId = this.userService.GetUserIdFromEmailAddress(this.CurrentUserEmailAddress);
                        
                        var jsonResult = await this.apiService.ChangePlanForSubscriptionAsync(subscriptionDetail.Id, subscriptionDetail.PlanId).ConfigureAwait(false);
                        var changePlanOperationStatus = OperationStatusEnum.InProgress;

                        if (jsonResult != null && jsonResult.OperationId != default)
                        {
                            int _counter = 0;

                            //loop untill the operation status has moved away from inprogress or notstarted, generally this will be the result of webhooks' action aganist this operation
                            while (OperationStatusEnum.InProgress.Equals(changePlanOperationStatus) || OperationStatusEnum.NotStarted.Equals(changePlanOperationStatus))
                            {
                                var changePlanOperationResult = await this.apiService.GetOperationStatusResultAsync(subscriptionDetail.Id, jsonResult.OperationId).ConfigureAwait(false);
                                changePlanOperationStatus = changePlanOperationResult.Status;

                                this.logger.Info(HttpUtility.HtmlEncode($"Plan Change Progress. SubscriptionId: {subscriptionDetail.Id} ToPlan: {subscriptionDetail.PlanId} UserId: ***** OperationId: {jsonResult.OperationId} Operationstatus: { changePlanOperationStatus }."));
                                await this.applicationLogService.AddApplicationLog($"Plan Change Progress. SubscriptionId: {subscriptionDetail.Id} ToPlan: {subscriptionDetail.PlanId} UserId: {currentUserId} OperationId: {jsonResult.OperationId} Operationstatus: { changePlanOperationStatus }.").ConfigureAwait(false);

                                //wait and check every 5secs
                                await Task.Delay(5000);
                                _counter++;
                                if (_counter > 100)
                                {
                                    //if loop has been executed for more than 100 times then break, to avoid infinite loop just in case
                                    break;
                                }
                            }

                            if (changePlanOperationStatus == OperationStatusEnum.Succeeded)
                            {
                                this.logger.Info(HttpUtility.HtmlEncode($"Plan Change Success. SubscriptionId: {subscriptionDetail.Id} ToPlan : {subscriptionDetail.PlanId} UserId: ***** OperationId: {jsonResult.OperationId}."));
                                await this.applicationLogService.AddApplicationLog($"Plan Change Success. SubscriptionId: {subscriptionDetail.Id} ToPlan: {subscriptionDetail.PlanId} UserId: {currentUserId} OperationId: {jsonResult.OperationId}.").ConfigureAwait(false);
                            }
                            else
                            {
                                this.logger.Info(HttpUtility.HtmlEncode($"Plan Change Failed. SubscriptionId: {subscriptionDetail.Id} ToPlan : {subscriptionDetail.PlanId} UserId: ****** OperationId: {jsonResult.OperationId} Operation status { changePlanOperationStatus }."));
                                await this.applicationLogService.AddApplicationLog($"Plan Change Failed. SubscriptionId: {subscriptionDetail.Id} ToPlan: {subscriptionDetail.PlanId} UserId: {currentUserId} OperationId: {jsonResult.OperationId} Operation status { changePlanOperationStatus }.").ConfigureAwait(false);

                                throw new MarketplaceException($"Plan change operation failed with operation status {changePlanOperationStatus}.");
                            }
                        }
                    }
                    catch (MarketplaceException fex)
                    {
                        this.TempData["ErrorMsg"] = fex.Message;
                    }
                }

                return this.RedirectToAction(nameof(this.Subscriptions));
            }
            catch (Exception ex)
            {
                this.logger.LogError($"Message:{ex.Message} :: {ex.InnerException}   ");
                return this.View("Error", ex);
            }
        }

        return this.RedirectToAction(nameof(this.Index));
    }

    /// <summary>
    /// Changes the quantity plan.
    /// </summary>
    /// <param name="subscriptionDetail">The subscription detail.</param>
    /// <returns>Changes subscription quantity.</returns>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangeSubscriptionQuantity(SubscriptionResult subscriptionDetail)
    {
        this.logger.Info(HttpUtility.HtmlEncode($"Home Controller / ChangeSubscriptionPlan  subscriptionDetail:{JsonSerializer.Serialize(subscriptionDetail)}"));
        if (this.User.Identity.IsAuthenticated)
        {
            try
            {
                if (subscriptionDetail != null && subscriptionDetail.Id != default && subscriptionDetail.Quantity > 0)
                {
                    try
                    {
                        //initiate change quantity
                        var currentUserId = this.userService.GetUserIdFromEmailAddress(this.CurrentUserEmailAddress);
                        
                        if (this.subscriptionService.GetPartnerSubscription(this.CurrentUserEmailAddress, subscriptionDetail.Id).FirstOrDefault() == null)
                        {
                            this.logger.LogError($"Cannot find subscription or subscription associated to the current user");
                            return this.RedirectToAction(nameof(this.Index));
                        }

                        var jsonResult = await this.apiService.ChangeQuantityForSubscriptionAsync(subscriptionDetail.Id, subscriptionDetail.Quantity).ConfigureAwait(false);
                        var changeQuantityOperationStatus = OperationStatusEnum.InProgress;
                        if (jsonResult != null && jsonResult.OperationId != default)
                        {
                            int _counter = 0;

                            while (OperationStatusEnum.InProgress.Equals(changeQuantityOperationStatus) || OperationStatusEnum.NotStarted.Equals(changeQuantityOperationStatus))
                            {
                                //loop untill the operation status has moved away from inprogress or notstarted, generally this will be the result of webhooks' action aganist this operation
                                var changeQuantityOperationResult = await this.apiService.GetOperationStatusResultAsync(subscriptionDetail.Id, jsonResult.OperationId).ConfigureAwait(false);
                                changeQuantityOperationStatus = changeQuantityOperationResult.Status;

                                this.logger.Info(HttpUtility.HtmlEncode($"Quantity Change Progress. SubscriptionId: {subscriptionDetail.Id} ToQuantity: {subscriptionDetail.Quantity} UserId: **** OperationId: {jsonResult.OperationId} Operationstatus: { changeQuantityOperationStatus }."));
                                await this.applicationLogService.AddApplicationLog($"Quantity Change Progress. SubscriptionId: {subscriptionDetail.Id} ToQuantity: {subscriptionDetail.Quantity} UserId: {currentUserId} OperationId: {jsonResult.OperationId} Operationstatus: { changeQuantityOperationStatus }.").ConfigureAwait(false);

                                //wait and check every 5secs
                                await Task.Delay(5000);
                                _counter++;
                                if (_counter > 100)
                                {
                                    //if loop has been executed for more than 100 times then break, to avoid infinite loop just in case
                                    break;
                                }
                            }

                            if (changeQuantityOperationStatus == OperationStatusEnum.Succeeded)
                            {
                                this.logger.Info(HttpUtility.HtmlEncode($"Quantity Change Success. SubscriptionId: {subscriptionDetail.Id} ToQuantity: {subscriptionDetail.Quantity} UserId: ***** OperationId: {jsonResult.OperationId}."));
                                await this.applicationLogService.AddApplicationLog($"Quantity Change Success. SubscriptionId: {subscriptionDetail.Id} ToQuantity: {subscriptionDetail.Quantity} UserId: {currentUserId} OperationId: {jsonResult.OperationId}.").ConfigureAwait(false);
                            }
                            else
                            {
                                this.logger.Info(HttpUtility.HtmlEncode($"Quantity Change Failed. SubscriptionId: {subscriptionDetail.Id} ToQuantity: {subscriptionDetail.Quantity} UserId: ***** OperationId: {jsonResult.OperationId} Operationstatus: { changeQuantityOperationStatus }."));
                                await this.applicationLogService.AddApplicationLog($"Quantity Change Failed. SubscriptionId: {subscriptionDetail.Id} ToQuantity: {subscriptionDetail.Quantity} UserId: {currentUserId} OperationId: {jsonResult.OperationId} Operationstatus: { changeQuantityOperationStatus }.").ConfigureAwait(false);
                                    
                                throw new MarketplaceException($"Quantity Change operation failed with operation status {changeQuantityOperationStatus}.");
                            }
                        }
                    }
                    catch (MarketplaceException fex)
                    {
                        this.TempData["ErrorMsg"] = fex.Message;
                        this.logger.LogError($"Message:{fex.Message} :: {fex.InnerException}   ");
                    }
                }

                return this.RedirectToAction(nameof(this.Subscriptions));
            }
            catch (Exception ex)
            {
                this.logger.LogError($"Message:{ex.Message} :: {ex.InnerException}   ");
                return this.View("Error", ex);
            }
        }
        else
        {
            return this.RedirectToAction(nameof(this.Index));
        }
    }

    /// <summary>
    /// Views the subscription.
    /// </summary>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="operation">The operation.</param>
    /// <returns> Subscriptions View. </returns>
    public IActionResult ViewSubscription(Guid subscriptionId, string planId, string operation)
    {
        try
        {
            SubscriptionResultExtension subscriptionDetail = new SubscriptionResultExtension();

            if (this.User.Identity.IsAuthenticated)
            {
                var userId = this.userService.AddUser(this.GetCurrentUserDetail());
                var currentUserId = this.userService.GetUserIdFromEmailAddress(this.CurrentUserEmailAddress);
                this.subscriptionService = new SubscriptionService(this.subscriptionRepository, this.planRepository, userId);
                var planDetails = this.planRepository.GetById(planId);
                this.TempData["ShowWelcomeScreen"] = false;
                subscriptionDetail = this.subscriptionService.GetPartnerSubscription(this.CurrentUserEmailAddress, subscriptionId).FirstOrDefault();
                if (subscriptionDetail == null)
                {
                    this.logger.LogError($"Cannot find subscription or subscription associated to the current user");
                    return this.RedirectToAction(nameof(this.Index));
                }
                subscriptionDetail.ShowWelcomeScreen = false;
                subscriptionDetail.CustomerEmailAddress = this.CurrentUserEmailAddress;
                subscriptionDetail.CustomerName = this.CurrentUserName;
                subscriptionDetail.SubscriptionParameters = this.subscriptionService.GetSubscriptionsParametersById(subscriptionId, planDetails.PlanGuid);
                subscriptionDetail.IsAutomaticProvisioningSupported = Convert.ToBoolean(this.applicationConfigRepository.GetValueByName("IsAutomaticProvisioningSupported"));
            }

            return this.View("Index", subscriptionDetail);
        }
        catch (Exception ex)
        {
            this.logger.Error($"Unhandled error in HomeController: {ex.Message}", ex);
            return this.View("Error", ex);
        }
    }


}