// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for license information.

using System;
using System.Collections.Generic;
using Marketplace.SaaS.Accelerator.Services.Models;

namespace Marketplace.SaaS.Accelerator.CustomerSite.Models;

public enum StepState
{
    Locked,
    NotStarted,
    InProgress,
    Complete,
    Failed,
}

public class SetupViewModel
{
    public Guid AmpSubscriptionId { get; set; }
    public string SubscriptionName { get; set; }
    public string PlanId { get; set; }
    public Guid TenantId { get; set; }

    /// <summary>
    /// The tenant already runs Read and Understood under ZoHo (direct) billing, so completing Setup
    /// moves it to this Marketplace subscription. Drives the migration banner. From the persisted
    /// Subscriptions.ZoHoMigrationDetectedUtc, because the live lookup stops reporting ZoHo once the
    /// region step has run.
    /// </summary>
    public bool ExistingZoHoCustomer { get; set; }

    /// <summary>
    /// An existing ZoHo customer whose Marketplace subscription is still waiting for the publisher to
    /// activate it. The region step is held (not auto-saved) until then.
    /// </summary>
    public bool AwaitingPublisherActivation { get; set; }

    /// <summary>
    /// Every checklist step is complete: terms (when required), region, consent, every enrolled site
    /// granted, and Teams activity consent.
    /// </summary>
    public bool SetupComplete =>
        this.Step1 == StepState.Complete
        && (this.StepTerms == StepState.Complete || (this.Terms != null && !this.Terms.Required))
        && this.Step2 == StepState.Complete
        && this.Step3 == StepState.Complete
        && this.Step4 == StepState.Complete
        && this.Step5 == StepState.Complete;

    /// <summary>
    /// Show the ZoHo migration banner and the site-step reminder for an existing ZoHo customer -- also
    /// once Setup is complete: that can be a day before Read and Understood moves the tenant onto this
    /// subscription, and each site still has to be opened once after the move.
    /// </summary>
    public bool ShowZoHoMigrationNotice => this.ExistingZoHoCustomer;

    /// <summary>
    /// Setup's Function1 lookup shows the tenant already moved onto Marketplace billing (TenantRegions
    /// provider MarketplaceSaaS). Chooses the "open the app on each site now" wording; false (the
    /// "before the move" wording) when the lookup didn't run, failed or still shows ZoHo.
    /// </summary>
    public bool TenantMovedToMarketplace { get; set; }

    public StepState Step1 { get; set; } = StepState.Complete;

    /// <summary>
    /// Terms gate (Microsoft Standard Contract + publisher amendment). Sits between Step 1 and the
    /// region step; while it is not Complete every later step that isn't already done is Locked and
    /// every mutating Setup action refuses. Not rendered when <see cref="TermsStepViewModel.Required"/> is false.
    /// </summary>
    public StepState StepTerms { get; set; }

    /// <summary>True while the terms gate is blocking the rest of the checklist.</summary>
    public bool TermsBlocking { get; set; }

    public StepState Step2 { get; set; }
    public StepState Step3 { get; set; }
    public StepState Step4 { get; set; }
    public StepState Step5 { get; set; }

    public TermsStepViewModel Terms { get; set; }
    public RegionPickerViewModel RegionPicker { get; set; }
    public ConsentStepViewModel Consent { get; set; }
    public ConsentStepViewModel TeamsActivity { get; set; }
    public IReadOnlyList<SiteRowViewModel> Sites { get; set; } = new List<SiteRowViewModel>();

    public string FlashMessage { get; set; }
    public bool FlashIsError { get; set; }
}

public class TermsStepViewModel
{
    public bool Required { get; set; }
    public bool Accepted { get; set; }

    /// <summary>Gate on, not yet accepted, and a document URL is blank: the step cannot be actioned.</summary>
    public bool Misconfigured { get; set; }

    /// <summary>Documents currently configured (what an un-accepted subscription is shown).</summary>
    public TermsDocument MicrosoftContract { get; set; }
    public TermsDocument PublisherAmendment { get; set; }

    /// <summary>The recorded acceptance (what an accepted subscription is shown).</summary>
    public DateTime? AcceptedUtc { get; set; }
    public string AcceptedByUpn { get; set; }
    public string AcceptedMicrosoftContractUrl { get; set; }
    public string AcceptedMicrosoftContractVersion { get; set; }
    public string AcceptedPublisherAmendmentTitle { get; set; }
    public string AcceptedPublisherAmendmentUrl { get; set; }
    public string AcceptedPublisherAmendmentVersion { get; set; }
}

public class RegionPickerViewModel
{
    /// <summary>
    /// Existing ZoHo customer whose region Function1 could not confirm: no picker is offered, because
    /// the region is fixed by where the tenant's data already lives.
    /// </summary>
    public const string ExistingRegionUnconfirmedMode = "existing-unconfirmed";

    /// <summary>"detected" | "picker" | "fallback" | "saved" | <see cref="ExistingRegionUnconfirmedMode"/></summary>
    public string Mode { get; set; }
    public string SelectedRegion { get; set; }
    public string SelectedRegionFriendly { get; set; }
    public List<RegionSelector> Selectors { get; set; } = new();
    public bool FanOutComplete { get; set; }
    public DateTime? SelectedUtc { get; set; }
    public string SelectedByUpn { get; set; }
    public string ErrorMessage { get; set; }
}

public class ConsentStepViewModel
{
    public bool Granted { get; set; }
    public DateTime? GrantedUtc { get; set; }
    public string GrantedByUpn { get; set; }
}

public class SiteRowViewModel
{
    public int Id { get; set; }
    public string SharePointSiteUrl { get; set; }
    public string Status { get; set; }
    public string CurrentRole { get; set; }
    public DateTime? GrantedUtc { get; set; }
    public string FailureReason { get; set; }
    public bool CanDowngrade { get; set; }
    public bool CanReelevate { get; set; }
}
