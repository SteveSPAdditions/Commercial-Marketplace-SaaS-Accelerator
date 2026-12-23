using System;
using Marketplace.SaaS.Accelerator.DataAccess.Contracts;
using Marketplace.SaaS.Accelerator.DataAccess.Entities;
using Marketplace.SaaS.Accelerator.Services.Helpers;
using Marketplace.SaaS.Accelerator.Services.Models;
using Marketplace.SaaS.Accelerator.Services.Utilities;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Marketplace.SaaS.Accelerator.Services.Test;

/// <summary>
/// Existing-ZoHo-customer activation hold: detection from the Function1 lookup
/// (<see cref="ZoHoTenantGuard"/>), the hold decision shared by portal-entry auto-activation and
/// the Activate button (<see cref="ActivationHoldPolicy"/>), and the publisher email wording
/// (<see cref="ActivationHoldEmail"/>).
/// </summary>
[TestClass]
public class ActivationHoldTest
{
    private static TenantRegionInfo Lookup(string region, string provider, bool isFallback = false, bool? hasZoHoPlan = null, string zoHoCheckError = null)
        => new TenantRegionInfo { AzRegion = region, SubscriptionProvider = provider, IsFallback = isFallback, HasZoHoPlan = hasZoHoPlan, ZoHoCheckError = zoHoCheckError };

    // ---- ZoHoTenantGuard ----

    [TestMethod]
    public void ZoHoProviderWithRealRegionIsExistingCustomer()
    {
        Assert.IsTrue(ZoHoTenantGuard.IsExistingZoHoCustomer(Lookup("UK", "ZoHoBilling")));
        Assert.IsTrue(ZoHoTenantGuard.IsExistingZoHoCustomer(Lookup("USA", "zohobilling")), "provider match is case-insensitive");
    }

    [TestMethod]
    public void UnknownTenantIsNotZoHoEvenThoughFunction1DefaultsToZoHo()
    {
        // Function1 answers its DEFAULT provider (ZoHoBilling) when there is no TenantRegions row --
        // that must not flag every brand-new customer.
        Assert.IsFalse(ZoHoTenantGuard.IsExistingZoHoCustomer(Lookup("?", "ZoHoBilling")));
        Assert.IsFalse(ZoHoTenantGuard.IsExistingZoHoCustomer(Lookup(null, "ZoHoBilling")));
        Assert.IsFalse(ZoHoTenantGuard.IsExistingZoHoCustomer(Lookup("", "ZoHoBilling")));
    }

    [TestMethod]
    public void MarketplaceTenantIsNotZoHo()
    {
        // A resubscribing Marketplace customer.
        Assert.IsFalse(ZoHoTenantGuard.IsExistingZoHoCustomer(Lookup("UK", "MarketplaceSaaS")));
    }

    [TestMethod]
    public void FailedOrUnknownLookupFailsOpen()
    {
        Assert.IsFalse(ZoHoTenantGuard.IsExistingZoHoCustomer(null));
        Assert.IsFalse(ZoHoTenantGuard.IsExistingZoHoCustomer(Lookup("UK", "ZoHoBilling", isFallback: true)));
        Assert.IsFalse(ZoHoTenantGuard.IsExistingZoHoCustomer(Lookup("UK", null)), "an older Function1 without the provider field");
    }

    // ---- ZoHoTenantGuard: Function1's explicit HasZoHoPlan answer ----

    [TestMethod]
    public void ExplicitTrueIsZoHoEvenWithNoRegion()
    {
        // Case 3: a ZoHo row with no region (very old trials / testing plans) answers AzRegion "?".
        Assert.IsTrue(ZoHoTenantGuard.IsExistingZoHoCustomer(Lookup("?", "ZoHoBilling", hasZoHoPlan: true)));
        Assert.IsTrue(ZoHoTenantGuard.IsExistingZoHoCustomer(Lookup(null, "ZoHoBilling", hasZoHoPlan: true)));

        // Case 4: already MarketplaceSaaS, but a site still has a live ZoHo plan.
        Assert.IsTrue(ZoHoTenantGuard.IsExistingZoHoCustomer(Lookup("UK", "MarketplaceSaaS", hasZoHoPlan: true)));

        // A true a region gave is kept even if the combined lookup ended up as the fallback.
        Assert.IsTrue(ZoHoTenantGuard.IsExistingZoHoCustomer(Lookup("?", null, isFallback: true, hasZoHoPlan: true)));
    }

    [TestMethod]
    public void ExplicitFalseIsNotZoHoEvenWithAZoHoProviderAndRegion()
    {
        // Case 5 (fully migrated, only cancelled/deleted ZoHo rows left) and case 6 (no row at all).
        Assert.IsFalse(ZoHoTenantGuard.IsExistingZoHoCustomer(Lookup("UK", "MarketplaceSaaS", hasZoHoPlan: false)));
        Assert.IsFalse(ZoHoTenantGuard.IsExistingZoHoCustomer(Lookup("?", "ZoHoBilling", hasZoHoPlan: false)));
        Assert.IsFalse(ZoHoTenantGuard.IsExistingZoHoCustomer(Lookup("UK", "ZoHoBilling", hasZoHoPlan: false)),
            "the explicit answer wins over the old region + provider rule");
    }

    [TestMethod]
    public void NullAnswerKeepsTodaysRule()
    {
        // A check that could not run: until the open decision is answered, behave exactly as before.
        Assert.IsTrue(ZoHoTenantGuard.IsExistingZoHoCustomer(Lookup("UK", "ZoHoBilling", zoHoCheckError: "tenant DB unreachable")));
        Assert.IsFalse(ZoHoTenantGuard.IsExistingZoHoCustomer(Lookup("?", "ZoHoBilling", zoHoCheckError: "tenant lookup failed")));
        Assert.IsFalse(ZoHoTenantGuard.IsExistingZoHoCustomer(Lookup("UK", "MarketplaceSaaS", zoHoCheckError: "tenant DB unreachable")));
        Assert.IsFalse(ZoHoTenantGuard.IsExistingZoHoCustomer(Lookup("UK", "ZoHoBilling", isFallback: true, zoHoCheckError: "x")));
    }

    [TestMethod]
    public void AlreadyMarketplaceOnlyWhenTheRowIsKnown()
    {
        Assert.AreEqual(true, ZoHoTenantGuard.IsAlreadyMarketplace(Lookup("UK", "MarketplaceSaaS", hasZoHoPlan: true)));
        Assert.AreEqual(true, ZoHoTenantGuard.IsAlreadyMarketplace(Lookup("UK", "MarketplaceSaaS")));
        Assert.AreEqual(false, ZoHoTenantGuard.IsAlreadyMarketplace(Lookup("UK", "ZoHoBilling")));
        Assert.AreEqual(false, ZoHoTenantGuard.IsAlreadyMarketplace(Lookup("?", "ZoHoBilling", hasZoHoPlan: true)), "a ZoHo row with no region");
        Assert.IsNull(ZoHoTenantGuard.IsAlreadyMarketplace(Lookup("?", "ZoHoBilling")), "Function1's default provider says nothing");
        Assert.IsNull(ZoHoTenantGuard.IsAlreadyMarketplace(Lookup("UK", "MarketplaceSaaS", isFallback: true)));
        Assert.IsNull(ZoHoTenantGuard.IsAlreadyMarketplace(null));
    }

    // ---- ZoHoPlanAnswerAccumulator: combining regional Function1 answers ----

    [TestMethod]
    public void AnyRegionTrueWins()
    {
        var acc = new ZoHoPlanAnswerAccumulator();
        acc.Add("UK", false, null);
        acc.Add("USA", null, "tenant DB unreachable");
        acc.Add("CA", true, null);
        Assert.AreEqual(true, acc.HasZoHoPlan);
        Assert.IsNull(acc.ZoHoCheckError);
    }

    [TestMethod]
    public void OneRegionsNullNeverBecomesFalse()
    {
        var acc = new ZoHoPlanAnswerAccumulator();
        acc.Add("UK", false, null);
        acc.Add("USA", null, "tenant DB unreachable");
        Assert.IsNull(acc.HasZoHoPlan);
        StringAssert.Contains(acc.ZoHoCheckError, "[USA] tenant DB unreachable");
    }

    [TestMethod]
    public void FalseWhenTheRegionsThatAnsweredFoundNothing()
    {
        var acc = new ZoHoPlanAnswerAccumulator();
        acc.Add("UK", false, null);
        acc.Add("USA", false, null);
        Assert.AreEqual(false, acc.HasZoHoPlan);
        Assert.IsNull(acc.ZoHoCheckError);
    }

    [TestMethod]
    public void NoAnswerFromAnOlderFunction1IsNullWithoutAReason()
    {
        var acc = new ZoHoPlanAnswerAccumulator();
        acc.Add("UK", null, null);
        Assert.IsNull(acc.HasZoHoPlan);
        Assert.IsNull(acc.ZoHoCheckError, "an absent field is not a failed check");
        Assert.IsNull(new ZoHoPlanAnswerAccumulator().HasZoHoPlan, "no region answered");
    }

    [TestMethod]
    public void ZoHoAccumulator_EveryNullAnswerHasAWarning()
    {
        // No region answered (full AzRSvc outage) and an older AzRSvc without the field: still logged.
        StringAssert.Contains(new ZoHoPlanAnswerAccumulator().NullAnswerWarning, "no region answered");
        var old = new ZoHoPlanAnswerAccumulator();
        old.Add("UK", null, null);
        StringAssert.Contains(old.NullAnswerWarning, "no region answered");

        // A region's own reason is used when there is one.
        var failed = new ZoHoPlanAnswerAccumulator();
        failed.Add("USA", null, "tenant DB unreachable");
        Assert.AreEqual("[USA] tenant DB unreachable", failed.NullAnswerWarning);

        // An answer means nothing to warn about.
        var answered = new ZoHoPlanAnswerAccumulator();
        answered.Add("UK", false, null);
        Assert.IsNull(answered.NullAnswerWarning);
        answered.Add("USA", true, null);
        Assert.IsNull(answered.NullAnswerWarning);
    }

    // ---- ActivationHoldPolicy ----

    [TestMethod]
    public void PublicPaidPlanIsNotHeld()
    {
        var hold = ActivationHoldPolicy.Evaluate(existingZoHoCustomer: false, isPublicPlan: true, planId: "standard-monthly", isRepeatFreeTrial: false);
        Assert.IsFalse(hold.IsHeld);
        Assert.AreEqual(ActivationHoldKind.None, hold.Kind);
    }

    [TestMethod]
    public void ExistingZoHoCustomerIsHeldEvenOnAPublicPlan()
    {
        var hold = ActivationHoldPolicy.Evaluate(existingZoHoCustomer: true, isPublicPlan: true, planId: "standard-annual-20upm", isRepeatFreeTrial: false);
        Assert.IsTrue(hold.IsHeld);
        Assert.AreEqual(ActivationHoldKind.ExistingZoHoCustomer, hold.Kind);
        StringAssert.Contains(hold.PublisherReason, "Marketplace-Migration-ZoHo-PrivateOffer-Runbook.md", "the publisher must be pointed at the migration runbook");
        Assert.AreEqual(ActivationHoldPolicy.ZoHoCustomerMessage, hold.CustomerMessage);
    }

    [TestMethod]
    public void ZoHoCustomerMessageSuitsEndedPlansAndHidesTheReason()
    {
        var message = ActivationHoldPolicy.Evaluate(true, true, "standard-monthly", false).CustomerMessage;
        StringAssert.Contains(message, "already has, or has previously had, Read and Understood");
        StringAssert.Contains(message, "The publisher has been notified.");
        Assert.IsFalse(message.Contains("billed twice"), "wrong for customers whose ZoHo plans have ended");
        Assert.IsFalse(message.Contains("Legeris"));
        Assert.IsFalse(message.Contains("ZoHo"), "the internal hold reason never reaches the customer");
    }

    [TestMethod]
    public void ZoHoPublisherReasonCarriesTheMigrationChecks()
    {
        var reason = ActivationHoldPolicy.Evaluate(true, true, "standard-monthly", false).PublisherReason;
        StringAssert.Contains(reason, "within 30 days");
        StringAssert.Contains(reason, ActivationHoldPolicy.FulfillmentLifeCycleUrl);
        StringAssert.Contains(reason, "check which sites have converted");
        Assert.IsFalse(reason.Contains("free-trial plan"), "trial warning only for the free-trial plan");
    }

    [TestMethod]
    public void ZoHoFreeTrialPurchaseWarnsAboutExpiringTrials()
    {
        var reason = ActivationHoldPolicy.Evaluate(true, true, "free-trial", false).PublisherReason;
        StringAssert.Contains(reason, "turns a paying customer's converted sites into trials that expire");
    }

    [TestMethod]
    public void SwitchAdviceDependsOnWhetherTheTenantAlreadyMovedToMarketplace()
    {
        var stillZoHo = ActivationHoldPolicy.Evaluate(true, true, "standard-monthly", false, zoHoTenantAlreadyMarketplace: false).PublisherReason;
        StringAssert.Contains(stillZoHo, "only after TenantRegions shows MarketplaceSaaS");
        Assert.IsFalse(stillZoHo.Contains("no switch to wait for"));

        // Case 4: the tenant is already MarketplaceSaaS, so the wait-for-the-switch advice doesn't apply.
        var moved = ActivationHoldPolicy.Evaluate(true, true, "standard-monthly", false, zoHoTenantAlreadyMarketplace: true).PublisherReason;
        StringAssert.Contains(moved, "no switch to wait for");
        Assert.IsFalse(moved.Contains("only after TenantRegions shows MarketplaceSaaS"));

        var unknown = ActivationHoldPolicy.Evaluate(true, true, "standard-monthly", false).PublisherReason;
        StringAssert.Contains(unknown, "If it already shows MarketplaceSaaS");
    }

    [TestMethod]
    public void ZoHoTakesPrecedenceOverPrivatePlanAndRepeatTrial()
    {
        Assert.AreEqual(ActivationHoldKind.ExistingZoHoCustomer,
            ActivationHoldPolicy.Evaluate(true, isPublicPlan: false, planId: "enterprise-private", isRepeatFreeTrial: false).Kind);
        Assert.AreEqual(ActivationHoldKind.ExistingZoHoCustomer,
            ActivationHoldPolicy.Evaluate(true, isPublicPlan: true, planId: "free-trial", isRepeatFreeTrial: true).Kind);
    }

    [TestMethod]
    public void PrivatePlanIsHeldWithThePlanInTheReason()
    {
        var hold = ActivationHoldPolicy.Evaluate(false, isPublicPlan: false, planId: "enterprise-private", isRepeatFreeTrial: false);
        Assert.AreEqual(ActivationHoldKind.PrivatePlan, hold.Kind);
        StringAssert.Contains(hold.PublisherReason, "enterprise-private");
        Assert.AreEqual(ActivationHoldPolicy.GenericCustomerMessage, hold.CustomerMessage);
    }

    [TestMethod]
    public void RepeatFreeTrialIsHeld()
    {
        var hold = ActivationHoldPolicy.Evaluate(false, isPublicPlan: true, planId: "free-trial", isRepeatFreeTrial: true);
        Assert.AreEqual(ActivationHoldKind.RepeatFreeTrial, hold.Kind);
    }

    // ---- ActivationHoldEmail ----

    private static EmailContentModel Email(string subject, string body, bool copyToCustomer = true)
        => new EmailContentModel { Subject = subject, Body = body, ToEmails = "publisher@example.com", CopyToCustomer = copyToCustomer, SMTPHost = "smtp.example.com", Port = 587 };

    [TestMethod]
    public void PublisherCopyCarriesTheReasonInsideTheBody()
    {
        var hold = ActivationHoldPolicy.Evaluate(true, true, "standard-monthly", false);
        var original = Email("Pending Activation", "<html><body class=\"x\"><p>awaiting your action</p></body></html>");

        var publisher = ActivationHoldEmail.ForPublisher(original, hold);

        Assert.AreEqual("Pending Activation [Existing ZoHo customer]", publisher.Subject);
        StringAssert.StartsWith(publisher.Body, "<html><body class=\"x\"><p style=");
        StringAssert.Contains(publisher.Body, "Marketplace-Migration-ZoHo-PrivateOffer-Runbook.md");
        StringAssert.Contains(publisher.Body, "<p>awaiting your action</p>");
        Assert.AreEqual("publisher@example.com", publisher.ToEmails);
        Assert.AreEqual("smtp.example.com", publisher.SMTPHost);
        Assert.AreEqual(587, publisher.Port);
    }

    [TestMethod]
    public void OriginalStaysCleanForTheCustomerCopy()
    {
        // NotificationStatusHandler sends the ORIGINAL to the customer when CopyToCustomer is on:
        // the reason holds publisher-internal instructions and must not leak.
        var hold = ActivationHoldPolicy.Evaluate(true, true, "standard-monthly", false);
        var original = Email("Pending Activation", "<body><p>x</p></body>");

        ActivationHoldEmail.ForPublisher(original, hold);

        Assert.AreEqual("Pending Activation", original.Subject);
        Assert.AreEqual("<body><p>x</p></body>", original.Body);
    }

    [TestMethod]
    public void BodyWithoutBodyTagGetsTheNoticePrepended()
    {
        var hold = ActivationHoldPolicy.Evaluate(false, false, "enterprise-private", false);
        var publisher = ActivationHoldEmail.ForPublisher(Email(null, "<p>x</p>"), hold);

        Assert.AreEqual("Private plan", publisher.Subject);
        StringAssert.StartsWith(publisher.Body, "<p style=");
        StringAssert.EndsWith(publisher.Body, "<p>x</p>");
    }

    [TestMethod]
    public void ReasonTextIsHtmlEncoded()
    {
        // The plan id is Marketplace-supplied; it must not inject markup into the email.
        var hold = ActivationHoldPolicy.Evaluate(false, false, "<script>", false);
        var publisher = ActivationHoldEmail.ForPublisher(Email("S", "<p>x</p>"), hold);

        Assert.IsFalse(publisher.Body.Contains("<script>"));
        StringAssert.Contains(publisher.Body, "&lt;script&gt;");
    }

    [TestMethod]
    public void NoHoldReturnsTheEmailUnchanged()
    {
        var original = Email("Subscribed", "<p>x</p>");
        Assert.AreSame(original, ActivationHoldEmail.ForPublisher(original, ActivationHold.None));
        Assert.AreSame(original, ActivationHoldEmail.ForPublisher(original, null));
    }
    // ---- Late detection (Setup caught a ZoHo customer the landing page missed) ----

    private static IApplicationConfigRepository Config()
    {
        var config = new Mock<IApplicationConfigRepository>();
        config.Setup(x => x.GetValueByName("SMTPHost")).Returns("smtp.example.test");
        config.Setup(x => x.GetValueByName("SMTPPort")).Returns("587");
        config.Setup(x => x.GetValueByName("SMTPSslEnabled")).Returns("true");
        return config.Object;
    }

    private static readonly Guid SubId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid TenantId = Guid.Parse("66666666-7777-8888-9999-000000000000");

    [TestMethod]
    public void LateDetectionGoesToThePendingActivationRecipientsOnly()
    {
        var template = new EmailTemplate { ToRecipients = "ops@example.test", Cc = "cc@example.test", Bcc = "bcc@example.test" };
        var mail = ActivationHoldEmail.ForLateZoHoDetection(template, Config(), SubId, "Contoso", "Subscribed", TenantId, "UK");

        Assert.AreEqual("ops@example.test", mail.ToEmails);
        Assert.AreEqual("cc@example.test", mail.CCEmails);
        Assert.AreEqual("bcc@example.test", mail.BCCEmails);
        Assert.IsFalse(mail.CopyToCustomer);
        Assert.AreEqual("smtp.example.test", mail.SMTPHost);
        Assert.AreEqual(587, mail.Port);
        Assert.IsTrue(mail.SSL);
        StringAssert.Contains(mail.Subject, "Contoso");
        StringAssert.Contains(mail.Subject, "[Existing ZoHo customer]");
        StringAssert.Contains(mail.Body, SubId.ToString());
        StringAssert.Contains(mail.Body, TenantId.ToString());
        StringAssert.Contains(mail.Body, "Marketplace-Migration-ZoHo-PrivateOffer-Runbook.md");
    }

    [TestMethod]
    public void LateDetectionWordingDependsOnWhetherAlreadyActive()
    {
        var template = new EmailTemplate { ToRecipients = "ops@example.test" };

        var active = ActivationHoldEmail.ForLateZoHoDetection(template, Config(), SubId, "C", "Subscribed", TenantId, "UK");
        StringAssert.Contains(active.Body, "billed by both ZoHo and Microsoft");

        var waiting = ActivationHoldEmail.ForLateZoHoDetection(template, Config(), SubId, "C", "PendingActivation", TenantId, "UK");
        StringAssert.Contains(waiting.Body, "Do NOT activate it");
        Assert.IsFalse(waiting.Body.Contains("billed by both"));
        StringAssert.Contains(waiting.Body, "within 30 days", "a held purchase still has the 30-day limit");
        Assert.IsFalse(active.Body.Contains("within 30 days"), "already activated: no 30-day advice");
        StringAssert.Contains(active.Body, "check which sites have converted");
    }

    [TestMethod]
    public void LateDetectionOfATenantWithNoRegionSaysToSetItInZoHo()
    {
        var template = new EmailTemplate { ToRecipients = "ops@example.test" };
        var mail = ActivationHoldEmail.ForLateZoHoDetection(template, Config(), SubId, "C", "PendingActivation", TenantId, "?");
        StringAssert.Contains(mail.Body, "set the region on the tenant&#39;s ZoHo customer record");

        var withRegion = ActivationHoldEmail.ForLateZoHoDetection(template, Config(), SubId, "C", "PendingActivation", TenantId, "UK");
        Assert.IsFalse(withRegion.Body.Contains("ZoHo customer record"));
    }

    [TestMethod]
    public void LateDetectionAddsTheFreeTrialAndCase4Advice()
    {
        var template = new EmailTemplate { ToRecipients = "ops@example.test" };
        var trial = ActivationHoldEmail.ForLateZoHoDetection(template, Config(), SubId, "C", "PendingActivation", TenantId, "UK", "free-trial", false);
        StringAssert.Contains(trial.Body, "trials that expire");

        var moved = ActivationHoldEmail.ForLateZoHoDetection(template, Config(), SubId, "C", "Subscribed", TenantId, "UK", "standard-monthly", true);
        StringAssert.Contains(moved.Body, "no switch to wait for");
    }

    [TestMethod]
    public void LateDetectionWithNoRecipientsBuildsNothing()
    {
        Assert.IsNull(ActivationHoldEmail.ForLateZoHoDetection(null, Config(), SubId, "C", "Subscribed", TenantId, "UK"));
        Assert.IsNull(ActivationHoldEmail.ForLateZoHoDetection(new EmailTemplate(), Config(), SubId, "C", "Subscribed", TenantId, "UK"));
    }

    [TestMethod]
    public void LateDetectionEncodesTheSubscriptionName()
    {
        var template = new EmailTemplate { ToRecipients = "ops@example.test" };
        var mail = ActivationHoldEmail.ForLateZoHoDetection(template, Config(), SubId, "<b>x</b>", "Subscribed", TenantId, "UK");
        Assert.IsFalse(mail.Body.Contains("<b>x</b>"));
        StringAssert.Contains(mail.Body, "&lt;b&gt;x&lt;/b&gt;");
    }
}
