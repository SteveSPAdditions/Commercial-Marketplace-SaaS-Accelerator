# Metering re-test plan: standard-annual-20upm (20 users included)

Written 2026-11-23; checked against the RauMetering code and the ZoHo hold
changes on 2026-12-23. Goal: prove that a tenant on `standard-annual-20upm` with
23 notified users is billed for 3 units, without waiting a month for the first
monthly anniversary.

Test tenant: the demo E5 tenant hosted in the live UK region, purchased through
the offer's preview link.

No code changes are needed. Nothing in this plan has been checked against the
live app settings or databases, so do the pre-checks in section 2 first.

> **There is no Microsoft sandbox for metering.** The 3 units Microsoft accepts
> are really billed to the demo tenant, and so is the annual plan fee.

## 1. Who does what

Metering is owned by the **RauMetering function apps**, not the SaaS
Accelerator. Source: `D:\VSTFSWork\Legeris for SharePoint\RauMetering\`.

| Component | Role in this test |
|---|---|
| `rau-metering-writer` (`BoundaryProcessing` timer, every 15 min) | Counts notified users in the tenant DB, nets off the plan's included users, inserts one pending `UsageLedger` row. Never calls Microsoft. |
| `rau-metering-submit` (`SubmitPending` timer, :05 hourly) | Sends pending `UsageLedger` rows to Microsoft's `batchUsageEvent` API and records the response. |
| SaaS Accelerator (rau-portal / rau-admin) | Purchase, activation and the ChangePlan webhook only. Sends the `Activated` / `PlanChanged` signal that populates `TenantRegions.MarketplaceTermStartUtc` (home master) and the tenant DB plan id, which the writer reads. R&U's daily subscriptions reconcile (`SaaSInitialiseSubscriptionsHandler`) also writes the term start, so it can arrive up to a day after activation. |
| AMP DB (`rauAMPSaaSDB`) | Holds the `UsageLedger` table. The writer owns its schema. |

Do not use the Accelerator's RecordUsage page or the retired MeteredTriggerJob
for this test. Both bypass the ledger.

## 2. Pre-checks (before buying anything)

1. **The count is notified users, not tenant headcount.** The writer counts
   distinct enabled, non-deleted, non-group users who were sent a request,
   reminder or overdue notice in the trailing 365 days. Check the demo tenant
   DB:
   ```sql
   SELECT TOP 3 SnapshotDateUtc, RunMode, ActiveUserCount, Status, MarketplacePlanId
   FROM dbo.TenantActiveUserSnapshots
   ORDER BY ComputedUtc DESC;
   ```
   If `ActiveUserCount` is under 23, send an acknowledgement request to all 23
   users first. At 20 or fewer the writer inserts a terminal `zero` row and
   nothing is submitted.

   This table is only a guide: it updates at the next daily snapshot, so sends
   made today don't show until tomorrow. The boundary run in section 5 counts
   live, so it sees today's sends.
2. **`rau-metering-writer` app settings.** Confirm all three are live:
   - `PlanIncludedUsers` = `standard-annual-20upm=20`
   - `PublicPlanIds` includes `standard-annual-20upm`
   - `FreeTrialPlanIds` includes `free-trial`

   The repo's `deploy\rau-metering.parameters.json` has them, but the deployed
   values are what count. Without the first, all 23 users are billed. Without
   the third, a boundary that falls during the trial bills every user (N = 0).
3. **rau-portal and rau-admin are running a build that includes commit
   c50f38d (2026-11-18).** The Accelerator's public plan allowlist is not an
   app setting or a json value: it is the compiled default
   `SaaSApiClientConfiguration.PublicPlanIdsDefault`, and that commit added
   `standard-annual-20upm` to it. So there is nothing to set, but both sites
   must have been published since that commit. On an older build the plan
   classifies as private-offer: self-service activation is skipped and manual
   activation in rau-admin demands a threshold.

   Leave `SaaSApiConfiguration__PublicPlanIds` unset on both App Services. If
   it is ever added it replaces the default entirely, so it would have to list
   all four plan ids.
4. **`AcceptSubscriptionUpdates` = true** in the AMP DB `ApplicationConfiguration`
   table. If false, the ChangePlan webhook in section 4 is rejected and the AMP
   DB diverges from Microsoft.
5. **No live subscription on the demo tenant.** One subscription per tenant.
   Unsubscribe first if one exists.
6. **No ZoHo history that would hold the purchase.** Once the ZoHo hold build
   (accelerator commit 6c16cd9) is live, any ZoHo plan, whatever its status,
   holds the purchase for manual activation. Check both:
   - UK MDB: the tenant's `TenantRegions` row is `MarketplaceSaaS` or absent.
     ```sql
     SELECT TenantId, AzureRegion, SubscriptionProvider, SubscriptionId
     FROM dbo.TenantRegions
     WHERE TenantId = '<tenant id>';
     ```
   - Tenant DB: no ZoHo site plan that is not cancelled or deleted (expect 0).
     ```sql
     SELECT COUNT(1) FROM Subscriptions
     WHERE FarmId = '<tenant id>' AND ISNULL(PlanCode, '') <> ''
       AND ISNULL(LTRIM(RTRIM(Status)), '') NOT IN ('cancelled', 'deleted');
     ```

   If the row is `ZoHoBilling`, the purchase is held, and after activation the
   push does not store the subscription id on a ZoHo row. `SubscriptionId` and
   `MarketplaceTermStartUtc` stay empty until the region reconcile switches the
   tenant, the day after Setup saves the region, so the check in section 3 fails
   until then. Use a tenant without ZoHo history, or allow that extra day.
7. **Function master keys** for both `rau-metering-writer` and
   `rau-metering-submit` (Function App > App keys).

## 3. Subscribe on the free trial

Starting on the trial and upgrading is the path nearly every customer takes,
and it is the only way to test that the plan change reaches the tenant DB. If
it does not, the writer keeps seeing `free-trial` and suppresses billing
forever with no error.

If you only want to test the 20-user netting, buy `standard-annual-20upm`
directly and skip section 4.

1. Buy `free-trial` through the preview link, activate, and complete the setup
   wizard.
2. If the demo tenant's purchaser has ever held a trial, the repeat-trial guard
   parks the subscription in PendingActivation. Activate it manually in
   rau-admin and carry on.
3. Confirm the row in the **UK regional MDB**:
   ```sql
   SELECT TenantId, SubscriptionProvider, SubscriptionId, MarketplaceTermStartUtc
   FROM dbo.TenantRegions
   WHERE TenantId = '<tenant id>';
   ```
   Need: `SubscriptionProvider = 'MarketplaceSaaS'`, `SubscriptionId` not null,
   `MarketplaceTermStartUtc` not null. The term start can lag activation
   because Microsoft populates it slightly late.

## 4. Upgrade to the annual plan

1. Change plan to `standard-annual-20upm` from the Azure portal or the M365
   admin centre.
2. Verify all three before going further:
   - AMP DB `Subscriptions.AmpplanId` = `standard-annual-20upm`.
   - Tenant DB `Subscriptions.MarketplacePlanId` = `standard-annual-20upm`,
     with exactly one distinct pair. This is the writer's own query
     (`SnapshotSql.ResolveIdentity`): it ignores a cancelled or deleted ZoHo row
     once a Marketplace row carries the plan.
     ```sql
     SELECT DISTINCT AMPSubscriptionId, MarketplacePlanId
     FROM Subscriptions
     WHERE (AMPSubscriptionId IS NOT NULL OR MarketplacePlanId IS NOT NULL)
       AND NOT (ISNULL(PlanCode, '') <> '' AND ISNULL(Status, '') IN ('cancelled', 'deleted')
                AND EXISTS (SELECT 1 FROM Subscriptions saas
                            WHERE ISNULL(saas.PlanCode, '') = '' AND saas.MarketplacePlanId IS NOT NULL));
     ```
     Two rows here cause an identity-conflict refusal.
   - UK MDB `TenantRegions.MarketplaceTermStartUtc` is populated.
3. **Record the current `MarketplaceTermStartUtc` value.** You restore it in
   section 7.

   Original value: `____________________`

## 5. Force the writer

1. Backdate the term start in the **UK regional MDB** so the monthly
   anniversary lands 20 minutes from now:
   ```sql
   UPDATE dbo.TenantRegions
   SET MarketplaceTermStartUtc = DATEADD(MINUTE, 20, DATEADD(MONTH, -1, SYSUTCDATETIME()))
   WHERE TenantId = '<tenant id>';
   ```
   Fire the writer straight after this. The term-start write only ever moves
   the date forward, so a `PlanChanged` or `Renewed` push, or R&U's daily
   subscriptions reconcile, puts the real term start back over the backdate.
2. Fire the boundary run straight away (or wait for the next 15-minute timer):
   ```http
   POST https://rau-metering-writer.azurewebsites.net/admin/functions/BoundaryProcessing
   x-functions-key: <master key>
   Content-Type: application/json

   {}
   ```
   A 202 means the host queued the run. The portal's Code + Test > Test/Run on
   the function does the same thing.
3. Check the ledger in the AMP DB:
   ```sql
   SELECT Id, AMPSubscriptionId, PlanId, PeriodStartUtc, EffectiveStartUtc,
          ActiveUserCount, ThresholdApplied, Units, Status, SkipReason
   FROM dbo.UsageLedger
   WHERE TenantId = '<tenant id>'
   ORDER BY Id DESC;
   ```
   Expected new row:

   | Column | Expected |
   |---|---|
   | `PlanId` | `standard-annual-20upm` |
   | `ActiveUserCount` | 23 |
   | `ThresholdApplied` | 20 |
   | `Units` | 3 |
   | `Status` | `pending` |

If you miss the 20-minute window, fire the function anyway. The writer
late-processes a missed period for up to 18 hours after the anniversary.

## 6. Force the submit

1. Fire the submitter (or wait for :05 past the hour):
   ```http
   POST https://rau-metering-submit.azurewebsites.net/admin/functions/SubmitPending
   x-functions-key: <master key>
   Content-Type: application/json

   {}
   ```
2. Re-query the ledger row:
   ```sql
   SELECT Id, Units, Status, Attempts, LastAttemptUtc, MsftUsageEventId,
          AcceptedUtc, LastResponse
   FROM dbo.UsageLedger
   WHERE TenantId = '<tenant id>'
   ORDER BY Id DESC;
   ```
   Success is `Status = accepted` (or `duplicate`, which also counts as
   success) with a `MsftUsageEventId`. On rejection, `LastResponse` holds
   Microsoft's raw JSON.

The submitter only sends rows whose `EffectiveStartUtc` is under 23.5 hours
old. Older rows are marked `expired` and never sent, so do not leave a pending
row overnight.

## 7. Clean up

1. **Restore the real term start immediately**, or the next real anniversary is
   wrong. The next daily subscriptions reconcile would also put it back (the
   write only moves the date forward), but don't rely on that:
   ```sql
   UPDATE dbo.TenantRegions
   SET MarketplaceTermStartUtc = '<original value from section 4>'
   WHERE TenantId = '<tenant id>';
   ```
2. Leave the ledger row in place as a record. Its `PeriodStartUtc` is a
   synthetic date, so it will not collide with the real first period.
3. Partner Center usage reports show the accepted event after a day or more.
   Trust the ledger row first.
4. To get the annual fee refunded, cancel inside the 72-hour window. The 3
   metered units are not refunded. Cancelling starts the demo tenant's 7-day
   unsubscribe purge.
5. **Cancelling does not stop metering.** An unsubscribed subscription is
   metered until its term ends (`TermEndRule`): the later of the term start plus
   12 months and the AMP `EndDate`, so about a year on `P1Y`. After a refund
   cancel, expect the writer to keep producing a ledger row every month for the
   rest of that year. Microsoft will probably refuse them (`MeteringRowRejected`),
   or they become `SkippedNoSnapshot` rows if the purge removes the tenant
   database. Treat these as expected test noise, not a fault.

## 8. If something goes wrong

| Ledger result | Likely cause |
|---|---|
| No row at all | The home master's `TenantRegions` row is not `MarketplaceSaaS` with a `SubscriptionId` and `MarketplaceTermStartUtc` (for a ZoHo tenant, not until the switch: pre-check 6); the backdate was reset by a push or the reconcile (section 5); a master could not be read and the run was deferred; the subscription is unsubscribed and past its term end (`MeteringAfterTermEnd`); or the tenant DB was unreachable. Search the writer's logs for `MeteringBoundaryProcessed`. |
| `skipped`, `SuppressedFreeTrial` | Tenant DB plan id is still `free-trial`: the `PlanChanged` signal did not land. |
| `skipped`, `SkippedNoThreshold` | The writer's `PublicPlanIds` is missing `standard-annual-20upm`. |
| `skipped`, `SkippedPlanUnknown` | Tenant DB `Subscriptions.MarketplacePlanId` is null. |
| `skipped`, `RefusedIdentityConflict` | More than one distinct (AMPSubscriptionId, MarketplacePlanId) pair in the tenant DB. |
| `zero` | Notified count is 20 or fewer. |
| `Units = 23` | `PlanIncludedUsers` is not set on the writer. |
| `pending` after submit, attempts rising | Batch call failed. `LastResponse` has the error; the next firing retries. |
| `expired` | Row sat pending for more than 23.5 hours. |

Application Insights events to search: `MeteringBoundaryProcessed`,
`MeteringSubmitHeartbeat`, `MeteringRowRejected`, `MeteringRowExpired`,
`MeteringMissedWindow`.

## 9. Related

- [Metering-Test-Guide.md](Metering-Test-Guide.md): general guide to the
  backdate and on-demand firing techniques used here.
- `D:\VSTFSWork\Legeris for SharePoint\RauMetering\README.md`: pipeline design,
  hosting and configuration.
