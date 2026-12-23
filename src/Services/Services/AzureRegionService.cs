// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Marketplace.SaaS.Accelerator.DataAccess.Context;
using Marketplace.SaaS.Accelerator.DataAccess.Contracts;
using Marketplace.SaaS.Accelerator.DataAccess.Entities;
using Marketplace.SaaS.Accelerator.Services.Configurations;
using Marketplace.SaaS.Accelerator.Services.Contracts;
using Marketplace.SaaS.Accelerator.Services.Models;
using Marketplace.SaaS.Accelerator.Services.Utilities;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Marketplace.SaaS.Accelerator.Services.Services;

/// <summary>
/// Calls AzRSvc Function1 for tenant-region lookup + selectors, and atomically
/// persists region selection + enqueues the cross-region fan-out event.
/// </summary>
public class AzureRegionService : IAzureRegionService
{
    private readonly HttpClient httpClient;
    private readonly SaaSApiClientConfiguration config;
    private readonly ISubscriptionTenantConsentRepository consentRepo;
    private readonly ISubscriptionsRepository subscriptionsRepo;
    private readonly IOutboxDispatcher dispatcher;
    private readonly ILogger<AzureRegionService> logger;

    public AzureRegionService(
        HttpClient httpClient,
        SaaSApiClientConfiguration config,
        ISubscriptionTenantConsentRepository consentRepo,
        ISubscriptionsRepository subscriptionsRepo,
        IOutboxDispatcher dispatcher,
        ILogger<AzureRegionService> logger)
    {
        this.httpClient = httpClient;
        this.config = config;
        this.consentRepo = consentRepo;
        this.subscriptionsRepo = subscriptionsRepo;
        this.dispatcher = dispatcher;
        this.logger = logger;
    }

    public async Task<TenantRegionInfo> GetTenantRegionAsync(Guid tenantId, CancellationToken ct)
    {
        var candidates = this.BuildCandidateUrls();
        if (candidates.Count == 0)
        {
            return this.FallbackResponse("No AzRegionSvc endpoints configured (set AzRegionSvcUrlTemplate + AzRegionSvcRegions, or AzRegionSvcUrl)");
        }

        var errors = new List<string>();

        // Union of the selector lists returned by every reachable region that couldn't identify the tenant
        // (AzRegion="?"), deduped by Key (case-insensitive, first-seen order preserved). Surfaced after the
        // loop when no region identifies the tenant, in preference to the static fallback. Union rather than
        // first-wins so that a partial Function1 rollout -- where only some regions yet emit the E5 DEV/LH
        // selectors -- still surfaces them if ANY region does, instead of a per-request coin-flip.
        var unassignedSelectors = new List<RegionSelector>();
        var unassignedSelectorKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Function1's explicit ZoHo answer, combined across every region that answered: true from any
        // region is kept even when that region could not identify the tenant (a ZoHo row with no
        // region answers AzRegion "?"), and one region's null never becomes false.
        var zoHo = new ZoHoPlanAnswerAccumulator();

        foreach (var (region, url) in candidates)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = JsonContent.Create(new { tenantId = tenantId.ToString(), checkZoHoPlans = true }),
                };
                using var resp = await this.httpClient.SendAsync(req, ct).ConfigureAwait(false);

                if (!resp.IsSuccessStatusCode)
                {
                    errors.Add($"[{region}] HTTP {(int)resp.StatusCode}");
                    continue;
                }

                var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var parsed = await JsonSerializer.DeserializeAsync<Function1Response>(
                    body,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true },
                    ct).ConfigureAwait(false);

                if (parsed == null)
                {
                    errors.Add($"[{region}] empty body");
                    continue;
                }

                zoHo.Add(region, parsed.HasZoHoPlan, parsed.ZoHoCheckError);

                var azRegion = string.IsNullOrWhiteSpace(parsed.AzRegion) ? "?" : parsed.AzRegion;
                if (azRegion == "?")
                {
                    // Function1 answers "?" both for an unknown tenant AND (HTTP 200 + Error) when its own
                    // lookup threw. The latter is indistinguishable downstream once merged into the union
                    // below, so surface it here -- it can hide an existing tenant (e.g. the ZoHo check).
                    if (!string.IsNullOrWhiteSpace(parsed.Error))
                    {
                        this.logger.LogWarning(
                            "Function1 in region {Region} returned an error for tenant {TenantId} (treated as not found there): {Error}",
                            region, tenantId, parsed.Error);
                    }

                    // Reachable, but this region can't identify the tenant (e.g. a new/unassigned tenant
                    // with no TenantRegions row). Its AzureRegionSelectors are still the authoritative,
                    // tenant-aware pick list -- Function1 gates E5 -> DEV/LH server-side -- so DON'T discard
                    // them. Merge them into the running union (dedup by Key) and keep scanning: if a later
                    // region DOES identify the tenant, that answer still wins; otherwise the union is
                    // surfaced after the loop, ahead of the static fallback.
                    if (parsed.AzureRegionSelectors != null)
                    {
                        foreach (var sel in parsed.AzureRegionSelectors)
                        {
                            if (sel?.Key != null && unassignedSelectorKeys.Add(sel.Key))
                            {
                                unassignedSelectors.Add(sel);
                            }
                        }
                    }

                    errors.Add($"[{region}] AzRegion=? ({parsed.AzureRegionSelectors?.Count ?? 0} selectors)");
                    continue;
                }

                return this.WithZoHoAnswer(
                    new TenantRegionInfo
                    {
                        AzRegion = azRegion,
                        AzureRegionSelectors = parsed.AzureRegionSelectors ?? new List<RegionSelector>(),
                        Error = parsed.Error,
                        IsFallback = false,
                        SubscriptionProvider = parsed.SubscriptionProvider,
                    },
                    zoHo,
                    tenantId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The CALLER cancelled (request aborted / its own time budget). An HttpClient
                // timeout also surfaces as a TaskCanceledException but with ct NOT cancelled -- that
                // is one slow region, recorded below so the scan moves on to the next region instead
                // of abandoning the lookup (which made the existing-ZoHo-customer check fail open).
                throw;
            }
            catch (Exception ex)
            {
                errors.Add($"[{region}] {ex.GetType().Name}: {ex.Message}");
            }
        }

        // No region identified the tenant. Prefer the live union of tenant-aware selectors from the
        // unassigned (AzRegion="?") responses over the static fallback -- Function1 is the authority
        // (incl. E5 DEV/LH), and the union is rollout-order-independent.
        if (unassignedSelectors.Count > 0)
        {
            return this.WithZoHoAnswer(
                new TenantRegionInfo
                {
                    AzRegion = "?",
                    AzureRegionSelectors = unassignedSelectors,
                    IsFallback = false,
                },
                zoHo,
                tenantId);
        }

        // Even the fallback keeps a ZoHo answer a region did give (e.g. "?" with no selectors).
        return this.WithZoHoAnswer(
            this.FallbackResponse("All AzRegionSvc endpoints failed: " + string.Join("; ", errors)),
            zoHo,
            tenantId);
    }

    /// <summary>
    /// Stamps the combined ZoHo answer onto a lookup result, logging every null answer as a Warning
    /// (with the regions' reasons, or "no region answered"). Until the open decision is answered, a null answer keeps today's behaviour
    /// (ZoHoTenantGuard's old region + provider rule).
    /// </summary>
    private TenantRegionInfo WithZoHoAnswer(TenantRegionInfo info, ZoHoPlanAnswerAccumulator zoHo, Guid tenantId)
    {
        info.HasZoHoPlan = zoHo.HasZoHoPlan;
        info.ZoHoCheckError = zoHo.ZoHoCheckError;
        var warning = zoHo.NullAnswerWarning;
        if (warning != null)
        {
            this.logger.LogWarning(
                "Function1 ZoHo plan check could not run for tenant {TenantId}; falling back to the region + provider rule: {Reason}",
                tenantId, warning);
        }

        return info;
    }

    /// <summary>
    /// Builds the ordered list of AzRSvc URLs to try. If the multi-region template is configured,
    /// returns one entry per region in randomised order. Otherwise falls back to the legacy single
    /// <see cref="SaaSApiClientConfiguration.AzRegionSvcUrl"/>.
    /// </summary>
    private List<(string Region, string Url)> BuildCandidateUrls()
    {
        var template = this.config.AzRegionSvcUrlTemplate;
        var regionsCsv = this.config.AzRegionSvcRegions;

        if (!string.IsNullOrWhiteSpace(template)
            && !string.IsNullOrWhiteSpace(regionsCsv)
            && template.IndexOf("{region}", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            var list = new List<(string, string)>();
            foreach (var raw in regionsCsv.Split(','))
            {
                var slug = raw.Trim();
                if (slug.Length == 0)
                {
                    continue;
                }
                var url = template.Replace("{region}", slug, StringComparison.OrdinalIgnoreCase);
                list.Add((slug, url));
            }
            Shuffle(list);
            return list;
        }

        if (!string.IsNullOrWhiteSpace(this.config.AzRegionSvcUrl))
        {
            return new List<(string, string)> { ("legacy", this.config.AzRegionSvcUrl) };
        }

        return new List<(string, string)>();
    }

    private static void Shuffle<T>(IList<T> list)
    {
        var rng = Random.Shared;
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = rng.Next(0, i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }

    public Task SaveRegionAsync(
        Guid ampSubscriptionId,
        Guid tenantId,
        string azureRegion,
        string actorUpn,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(azureRegion))
        {
            throw new ArgumentException("azureRegion is required", nameof(azureRegion));
        }

        var consent = this.consentRepo.GetByAmpSubscriptionId(ampSubscriptionId)
                      ?? new SubscriptionTenantConsent
                      {
                          AmpSubscriptionId = ampSubscriptionId,
                          TenantId = tenantId,
                      };

        var now = DateTime.UtcNow;
        consent.TenantId = tenantId;
        consent.AzureRegion = azureRegion;
        consent.AzureRegionSelectedUtc = now;
        consent.AzureRegionSelectedByUpn = actorUpn;

        // Detected region: resolving IS the fan-out completion. The daily ratification (reconcile)
        // job is the authority that propagates the TenantRegions row (SubscriptionProvider =
        // MarketplaceSaaS) into every regional database, so we do NOT synchronously call the
        // signaling endpoint here. By the time the installer returns to add sites the daily job
        // will have created the regional rows; marking complete now lets Setup proceed immediately.
        consent.TenantRegionsFanOutCompleteUtc = now;
        consent.FanOutFailureRegions = null;
        this.consentRepo.Save(consent);

        return Task.CompletedTask;
    }

    public async Task<bool> SaveRegionAndFanOutAsync(
        Guid ampSubscriptionId,
        Guid tenantId,
        string azureRegion,
        string actorUpn,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(azureRegion))
        {
            throw new ArgumentException("azureRegion is required", nameof(azureRegion));
        }

        var consent = this.consentRepo.GetByAmpSubscriptionId(ampSubscriptionId)
                      ?? new SubscriptionTenantConsent
                      {
                          AmpSubscriptionId = ampSubscriptionId,
                          TenantId = tenantId,
                      };

        // Retry safety. When a region was already saved for this subscription but the fan-out never
        // completed (i.e. this is a re-submit after a failure), FIRST ask Function1 whether the tenant is
        // already registered somewhere before re-dispatching. A prior attempt can partially or fully
        // succeed while still reporting failure -- e.g. the "outage" was just one region mid-zip-deploy, so
        // the signaling endpoint 404'd/503'd for a moment even though the TenantRegions row landed. If
        // Function1 now resolves the tenant, adopt its authoritative region and mark complete instead of
        // re-fanning-out (region is set-once; re-fanning a different pick over an existing registration
        // would diverge). If Function1 still can't resolve it (or the region service is itself down), fall
        // through and (re-)dispatch as normal.
        if (consent.AzureRegion != null && !consent.TenantRegionsFanOutCompleteUtc.HasValue)
        {
            var existing = await this.GetTenantRegionAsync(tenantId, ct).ConfigureAwait(false);
            if (existing != null && !string.IsNullOrWhiteSpace(existing.AzRegion) && existing.AzRegion != "?")
            {
                if (!string.Equals(existing.AzRegion, azureRegion, StringComparison.OrdinalIgnoreCase))
                {
                    this.logger.LogWarning(
                        "TenantRegionFanOut retry for subscription {SubscriptionId}: tenant {TenantId} is already registered in region {Existing} (Function1), which differs from the re-submitted '{Submitted}'. Adopting the registered region -- region is set-once.",
                        ampSubscriptionId, tenantId, existing.AzRegion, azureRegion);
                }

                this.logger.LogInformation(
                    "TenantRegionFanOut retry short-circuited for subscription {SubscriptionId}: tenant {TenantId} already registered in region {Region} -- marking complete without re-dispatch.",
                    ampSubscriptionId, tenantId, existing.AzRegion);

                consent.AzureRegion = existing.AzRegion;
                consent.AzureRegionSelectedUtc = DateTime.UtcNow;
                consent.AzureRegionSelectedByUpn = actorUpn;
                consent.TenantRegionsFanOutCompleteUtc = DateTime.UtcNow;
                consent.FanOutFailureRegions = null;
                this.consentRepo.Save(consent);
                return true;
            }
        }

        var now = DateTime.UtcNow;
        consent.TenantId = tenantId;
        consent.AzureRegion = azureRegion;
        consent.AzureRegionSelectedUtc = now;
        consent.AzureRegionSelectedByUpn = actorUpn;
        // A manually selected region is brand new to the regions, so it is NOT complete until the
        // push is confirmed below. The daily ratification can't be relied on to unblock the
        // installer here (it runs once a day and never marks this row complete).
        consent.TenantRegionsFanOutCompleteUtc = null;
        consent.FanOutFailureRegions = null;
        this.consentRepo.Save(consent);

        // Look up the AmpplanId for this subscription so the downstream consumer (Legeris
        // InitialiseSaasTenant) can derive the per-tenant Subscriptions.Status: "free-trial"
        // -> "trial", any other plan id -> "live". Null-tolerant for older subscription rows
        // that pre-date AmpplanId capture; consumer defaults to "live" with a warning log.
        var subscription = this.subscriptionsRepo.GetById(ampSubscriptionId);
        var planId = subscription?.AmpplanId;

        // Immediate push: call the fan-out (signaling) endpoint synchronously and wait. Only a
        // confirmed delivery marks the step complete; otherwise the caller surfaces a retry.
        var payload = new
        {
            eventType = "TenantRegionFanOut",
            saasSubscriptionId = ampSubscriptionId,
            assignedTenantId = tenantId,
            azureRegion,
            modifiedUtc = now,
            occurredBy = "Accelerator",
            actorUpn,
            planId,
        };
        var entry = new NotificationOutbox
        {
            EventType = "TenantRegionFanOut",
            EventJson = JsonSerializer.Serialize(payload),
            AmpSubscriptionId = ampSubscriptionId,
            IdempotencyKey = $"TenantRegionFanOut|{ampSubscriptionId:N}|{azureRegion}|{now:O}",
            CreatedUtc = now,
            NextAttemptUtc = now,
        };

        DispatchResult result;
        try
        {
            result = await this.dispatcher.TryDispatchAsync(entry, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            result = new DispatchResult { Outcome = DispatchOutcome.Transient, Error = $"{ex.GetType().Name}: {ex.Message}" };
        }

        if (result.Outcome == DispatchOutcome.Delivered)
        {
            this.logger.LogInformation(
                "TenantRegionFanOut delivered for subscription {SubscriptionId}, region {Region}, tenant {TenantId}.",
                ampSubscriptionId, azureRegion, tenantId);
            consent.TenantRegionsFanOutCompleteUtc = DateTime.UtcNow;
            consent.FanOutFailureRegions = null;
            this.consentRepo.Save(consent);
            return true;
        }

        // Not delivered: leave the region selected (so a retry re-uses it) but not complete. This is a
        // synchronous one-shot -- there is NO outbox retry -- so log it loudly (Warning): Setup Step 2 will
        // sit unresolved until the operator re-Saves or the underlying cause (e.g. RAU 503, an out-of-scope
        // region, or an unconfigured LegerisSignalingEndpointUrl) is fixed. result.Error / ResponseSnippet
        // carry the reason -- the same value written to consent.FanOutFailureRegions for the UI.
        this.logger.LogWarning(
            "TenantRegionFanOut NOT delivered for subscription {SubscriptionId}, region {Region}, tenant {TenantId}: {Outcome} {Error}. Response: {Snippet}",
            ampSubscriptionId, azureRegion, tenantId, result.Outcome, result.Error, result.ResponseSnippet);
        consent.FanOutFailureRegions = result.Error;
        this.consentRepo.Save(consent);
        return false;
    }

    private TenantRegionInfo FallbackResponse(string error)
    {
        var selectors = new List<RegionSelector>();
        if (!string.IsNullOrWhiteSpace(this.config.AzureRegionSelectorsFallback))
        {
            try
            {
                selectors = JsonSerializer.Deserialize<List<RegionSelector>>(
                    this.config.AzureRegionSelectorsFallback,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? new List<RegionSelector>();
            }
            catch
            {
                // Leave selectors empty; caller surfaces the empty-list state.
            }
        }
        return new TenantRegionInfo
        {
            AzRegion = "?",
            AzureRegionSelectors = selectors,
            Error = error,
            IsFallback = true,
        };
    }

    private class Function1Response
    {
        public string AzRegion { get; set; }
        public List<RegionSelector> AzureRegionSelectors { get; set; }
        public string Error { get; set; }
        public string SubscriptionProvider { get; set; }
        public bool? HasZoHoPlan { get; set; }
        public string ZoHoCheckError { get; set; }
    }
}
