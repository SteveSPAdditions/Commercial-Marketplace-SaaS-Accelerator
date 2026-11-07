# .NET 10 Upgrade - Summary

Completed 2026-11-07. The accelerator fork (AdminSite, CustomerSite, WebhookBuffer and the
libraries they share) moved from .NET 8 to .NET 10 and is live in the `rau` dev environment.
The full staged plan, decisions and verification log are in
[Dotnet10-Upgrade-Plan.md](Dotnet10-Upgrade-Plan.md). This page is the short version.

## Why

.NET 8 LTS support ended 2026-11-10. Microsoft warned that unpatched accelerators may fail
Marketplace transactions. .NET 10 is the current LTS (supported to November 2028). .NET 9 was
skipped: it is STS and already out of support. Upstream
`Azure/Commercial-Marketplace-SaaS-Accelerator` made the same move in release 10.0.0.

## What changed

### Projects and packages

- All nine projects target `net10.0`. `global.json` pins SDK `10.0.100` with
  `rollForward: latestFeature` (not upstream's `10.0.400`, which is not installed here).
- EF Core, ASP.NET Core and Microsoft.Extensions packages at 10.0.14.
  `Marketplace.SaaS.Client` 2.2.0 -> 3.0.0. `Microsoft.Identity.Web` 3.13 -> 4.18.
  Functions isolated worker 1.x -> 2.x (Worker 2.52.0, Worker.Sdk 2.1.0). Test packages
  (MSTest 3.11, Test.Sdk 18.11, Moq 4.20.72, coverlet 10.0.1) aligned across the three test
  projects.
- Removed packages that are now part of the shared framework (Bcl.AsyncInterfaces,
  DataProtection.Abstractions, several Microsoft.Extensions.Logging/Hosting packages,
  Mvc.ViewFeatures replaced by a `Microsoft.AspNetCore.App` framework reference,
  Microsoft.Data.SqlClient now transitive).
- **All `Microsoft.CodeAnalysis.*` pins removed.** They worked around a Roslyn version clash
  between the old Marketplace client and EF Design 8 that broke `dotnet ef migrations add`.
  Client 3.0.0 and EF Design 10 agree on Roslyn 4.8, so the clash is gone.
- Local tool manifest pins `dotnet-ef` 10.0.14. Deploy.ps1 and Upgrade.ps1 now call
  `dotnet tool restore` then `dotnet ef` instead of the global `dotnet-ef`.
- Explicit `System.Security.Cryptography.Pkcs` 10.0.14 floor in DataAccess to clear the
  NU1902/NU1903 advisories on the transitive 9.0.11.

### Code

One change. `Marketplace.SaaS.Client` 3.0.0 models `TermUnit` as a string-backed extensible
enum struct rather than an enum, so `ConversionHelper.cs` maps it to our `TermUnitEnum` by
name with a `P1M` fallback instead of casting. The SDK also defines a `PAY` term unit that
our enum does not; no current offer uses it.

### Deployment scripts

- `Deploy.ps1`: SDK pre-check is now .NET 10; `--runtime dotnet:10`; the App Service plan is
  created explicitly as Windows (`--is-linux false`).
- `Publish.ps1` and `Upgrade.ps1`: SDK pre-check added; before each zip deploy the script sets
  the App Service stack to `v10.0` **only if it differs**, waits for Kudu to answer after a
  real change, and retries the upload up to three times. The order matters: a .NET 10
  package on a `v8.0` stack fails to start (500.31), while a `v10.0` stack still runs the old
  package until the new one lands.
- `Upgrade.ps1` gained a UTF-8 BOM. Without it, Windows PowerShell 5.1 misreads the emoji in
  the file and reports seven parse errors. Pre-existing; unrelated to the framework.
- GitHub workflows, README, Installation-Instructions, the WebhookBuffer doc and CLAUDE.md
  updated to .NET 10.

## What was learned the hard way

Changing the runtime stack restarts the site **and its Kudu endpoint**. The first
`Publish.ps1` run fired the customer-portal upload immediately after the flip and Azure reset
the connection mid-transfer. The site was unaffected (old package kept running on the new
stack); a rerun with `-CustomerOnly` succeeded. The scripts now wait for Kudu. For hand-run
function app deploys, pause about 45 seconds between the flip and the upload.

## Verification

- Local: Release build 0 errors / 0 product warnings; Services.Test 81/81, WebhookBuffer.Test
  15/15; `dotnet ef migrations has-pending-model-changes` reports no drift (no migration
  needed, so `Publish.ps1` was the right deploy path).
- `rau-admin`, `rau-portal`: stack `v10.0`, Running, Always On. Startup traces show
  `Auth mode: Federated`. Zero exceptions after deploy. Calls to
  `marketplaceapi.microsoft.com` from both sites returned 200, proving the new Marketplace
  client and the managed-identity federated token path together. User signed in to both
  portals and exercised a subscription.
- `rau-webhook-buffer`: stack `v10.0`; Functions host 4.1055 Running with no errors;
  `WebhookReceiver` and `WebhookDispatcher` registered as dotnet-isolated. An unsigned probe
  of `/api/marketplace-webhook` returned 401 and the request is visible in Application
  Insights executing on the new worker.

Verification was done read-only from the agent shell with Az PowerShell (`Get-AzWebApp`,
`Invoke-AzRestMethod` for the Functions master key, `Invoke-AzOperationalInsightsQuery`
against the `readandunderstood-law` workspace). The az CLI cannot complete TLS verification
from that shell; deploys were run by the user.

## Not done here

- **AzRSvc and RauMetering** (Legeris repos) are separate function apps on .NET 8 and need
  the same treatment. Brief for that work:
  [AzRSvc-Dotnet10-Upgrade-Brief.md](AzRSvc-Dotnet10-Upgrade-Brief.md).
- The Postman lifecycle folder (Reinstate -> ChangePlan -> Unsubscribe against the dev
  subscription) was not run. It needs the HMAC secret and mutates the dev subscription.
- Upstream 10.0.0 also changed how the Subscribe webhook for auto-activation is handled
  (PR #903). Worth a diff against our self-service activation, as a separate task.
- Optional: add `PAY` to `TermUnitEnum`.

## Rollback

Set the stack back with `az webapp config set ... --net-framework-version v8.0` (or the
`functionapp` equivalent) and redeploy the previous zip. No database change was involved.
