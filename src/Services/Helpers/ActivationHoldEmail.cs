using System;
using System.Net;
using System.Text.RegularExpressions;
using Marketplace.SaaS.Accelerator.DataAccess.Contracts;
using Marketplace.SaaS.Accelerator.DataAccess.Entities;
using Marketplace.SaaS.Accelerator.Services.Models;
using Marketplace.SaaS.Accelerator.Services.Utilities;

namespace Marketplace.SaaS.Accelerator.Services.Helpers;

/// <summary>
/// Adds the hold reason to the publisher's pending-activation email. The stock PendingActivation
/// template only says a purchase "is awaiting your action for activation"; without the reason the
/// publisher cannot tell an existing-ZoHo-customer migration (run the runbook first) from a private
/// plan (capture N) or a repeat trial.
/// </summary>
public static class ActivationHoldEmail
{
    private static readonly Regex BodyOpenTag = new Regex(@"<body\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Returns a COPY of <paramref name="content"/> with the hold tag appended to the subject and the
    /// reason inserted at the top of the body. The original is left untouched so a customer copy
    /// (CopyToCustomer) can still be sent without the publisher-internal reason. Returns the original
    /// unchanged when there is no hold.
    /// </summary>
    /// <param name="content">The prepared email.</param>
    /// <param name="hold">The activation hold.</param>
    public static EmailContentModel ForPublisher(EmailContentModel content, ActivationHold hold)
    {
        if (content == null || hold == null || !hold.IsHeld)
        {
            return content;
        }

        var copy = Clone(content);

        var tag = hold.PublisherSubjectTag;
        if (!string.IsNullOrWhiteSpace(tag))
        {
            copy.Subject = string.IsNullOrWhiteSpace(copy.Subject) ? tag : $"{copy.Subject} [{tag}]";
        }

        if (!string.IsNullOrWhiteSpace(hold.PublisherReason))
        {
            var notice =
                "<p style=\"margin:0 0 16px 0;padding:12px 16px;border-left:4px solid #a4262c;background:#fde7e9;" +
                "font-family:'Segoe UI',Arial,sans-serif;font-size:14px;color:#323130;\">" +
                "<strong>Held for manual activation &mdash; " + WebUtility.HtmlEncode(tag ?? string.Empty) + ".</strong><br />" +
                WebUtility.HtmlEncode(hold.PublisherReason) +
                "</p>";

            var body = copy.Body ?? string.Empty;
            var match = BodyOpenTag.Match(body);
            copy.Body = match.Success
                ? body.Insert(match.Index + match.Length, notice)
                : notice + body;
        }

        return copy;
    }

    /// <summary>
    /// Email template whose recipients get publisher alerts. Held subscriptions are mailed through
    /// it already, so the late-detection alert goes to the same people.
    /// </summary>
    public const string PublisherAlertTemplateStatus = "PendingActivation";

    /// <summary>
    /// Publisher alert for an existing ZoHo customer that the landing-page check missed and Setup
    /// caught later. By then the subscription may already be active (billed by both ZoHo and
    /// Microsoft), so the publisher has to act now. Uses the PendingActivation template's To/Cc/Bcc
    /// and the portal's SMTP settings; never copied to the customer. Returns null when that template
    /// has no recipients, so the caller can log that nothing was sent.
    /// </summary>
    /// <param name="template">The PendingActivation email template (recipients only).</param>
    /// <param name="config">Application configuration, for the SMTP settings.</param>
    /// <param name="subscriptionId">The Marketplace subscription id.</param>
    /// <param name="subscriptionName">The subscription name.</param>
    /// <param name="subscriptionStatus">The local subscription status when detected.</param>
    /// <param name="tenantId">The purchaser tenant.</param>
    /// <param name="region">The tenant's Read and Understood region ("?" when it has none).</param>
    /// <param name="planId">The Marketplace plan id.</param>
    /// <param name="tenantAlreadyMarketplace">Whether TenantRegions already shows MarketplaceSaaS (null = not known).</param>
    public static EmailContentModel ForLateZoHoDetection(
        EmailTemplate template,
        IApplicationConfigRepository config,
        Guid subscriptionId,
        string subscriptionName,
        string subscriptionStatus,
        Guid tenantId,
        string region,
        string planId = null,
        bool? tenantAlreadyMarketplace = null)
    {
        if (template == null || (string.IsNullOrWhiteSpace(template.ToRecipients) && string.IsNullOrWhiteSpace(template.Bcc)))
        {
            return null;
        }

        var isActive = subscriptionStatus == SubscriptionStatusEnumExtension.Subscribed.ToString();
        var action = (isActive
            ? "This subscription is already active, so a customer whose ZoHo plans are still live is now billed by both ZoHo and Microsoft. "
              + "Agree the site inventory and any residual ZoHo credit with them. "
            : "This subscription is not active yet and is now held for you. Do NOT activate it until the ZoHo -> Marketplace "
              + "migration pre-checks are done: agree the site inventory and the residual ZoHo credit with the customer, and for "
              + "enterprise-private set TenantRegions.MeteredUserThreshold in every regional master. ")
            + ActivationHoldPolicy.ZoHoPublisherGuidance(planId, tenantAlreadyMarketplace, includeActivationAdvice: !isActive);

        // A very old ZoHo row (old trials, testing plans) has no region. The daily ZoHo sync copies the
        // ZoHo customer record's region over TenantRegions.AzureRegion, so it has to be set there.
        if (string.IsNullOrWhiteSpace(region) || region == "?")
        {
            action += " Read and Understood has no region for this tenant, so Setup cannot continue: set the region on the tenant's "
                + "ZoHo customer record (the daily ZoHo sync copies it over TenantRegions.AzureRegion), not only in TenantRegions.";
        }

        var name = string.IsNullOrWhiteSpace(subscriptionName) ? subscriptionId.ToString() : subscriptionName;
        var body =
            "<html><body style=\"font-family:'Segoe UI',Arial,sans-serif;font-size:14px;color:#323130;\">" +
            "<p style=\"margin:0 0 16px 0;padding:12px 16px;border-left:4px solid #a4262c;background:#fde7e9;\">" +
            "<strong>Existing ZoHo customer detected after purchase.</strong><br />" +
            "The check when the customer landed missed it; Setup caught it when the customer opened it.</p>" +
            "<p>" +
            "Subscription: " + WebUtility.HtmlEncode(name) + " (" + subscriptionId + ")<br />" +
            "Status: " + WebUtility.HtmlEncode(subscriptionStatus ?? string.Empty) + "<br />" +
            "Tenant: " + tenantId + "<br />" +
            "Read and Understood region: " + WebUtility.HtmlEncode(region ?? string.Empty) +
            "</p>" +
            "<p>" + WebUtility.HtmlEncode(action) + "</p>" +
            "<p>Runbook: Marketplace-Migration-ZoHo-PrivateOffer-Runbook.md</p>" +
            "</body></html>";

        return new EmailContentModel
        {
            Subject = $"Existing ZoHo customer detected after purchase: {name} [Existing ZoHo customer]",
            Body = body,
            ToEmails = template.ToRecipients,
            CCEmails = template.Cc,
            BCCEmails = template.Bcc,
            CopyToCustomer = false,
            FromEmail = config.GetValueByName("SMTPFromEmail"),
            Password = config.GetValueByName("SMTPPassword"),
            UserName = config.GetValueByName("SMTPUserName"),
            SMTPHost = config.GetValueByName("SMTPHost"),
            SSL = bool.TryParse(config.GetValueByName("SMTPSslEnabled"), out var ssl) && ssl,
            Port = int.TryParse(config.GetValueByName("SMTPPort"), out var port) ? port : 0,
        };
    }

    private static EmailContentModel Clone(EmailContentModel source)
    {
        return new EmailContentModel
        {
            FromEmail = source.FromEmail,
            UserName = source.UserName,
            Password = source.Password,
            Port = source.Port,
            SSL = source.SSL,
            Subject = source.Subject,
            SMTPHost = source.SMTPHost,
            Body = source.Body,
            ToEmails = source.ToEmails,
            CCEmails = source.CCEmails,
            BCCEmails = source.BCCEmails,
            CustomerEmail = source.CustomerEmail,
            CopyToCustomer = source.CopyToCustomer,
            IsActive = source.IsActive,
        };
    }
}
