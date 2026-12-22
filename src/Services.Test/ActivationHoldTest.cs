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
    private static TenantRegionInfo Lookup(string region, string provider, bool isFallback = false)
        => new TenantRegionInfo { AzRegion = region, SubscriptionProvider = provider, IsFallback = isFallback };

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
        StringAssert.Contains(hold.CustomerMessage, "billed twice");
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
