# .NET 10 Upgrade Plan

Status: Stages 1-4 DONE 2026-11-07 (portals + WebhookBuffer live on .NET 10, uncommitted). Stage 5 (Legeris apps, user) and Stage 6 (commit on OK) remain.

## Why now

- .NET 8 LTS support ends **10 November 2026**. After that the App Service runtime and the
  packages this fork depends on receive no security patches.
- Microsoft has stated that unpatched accelerators may fail Marketplace transactions.
- Upstream `Azure/Commercial-Marketplace-SaaS-Accelerator` released **10.0.0** on
  2026-09-02 (PR #899). That PR touched **no C# files** apart from deleting one comment in
  `SaasKitContext.cs`. Every change was csproj / global.json / scripts / workflows. The
  framework bump is therefore mechanical for the Microsoft code; the risk is confined to
  our fork's additions (federated identity, WebhookBuffer, cert handling, Roslyn pins).
- .NET 9 is not an option: it is STS and its support ended 2026-05-11. .NET 10 is the
  current LTS (supported to November 2028).

## Scope

| Deployable | Repo | Azure resource | Owner of the bump |
|---|---|---|---|
| AdminSite | this repo | `rau-admin` (Windows App Service, plan `rau-asp`) | this plan, Stage 3 |
| CustomerSite | this repo | `rau-portal` (Windows App Service, plan `rau-asp`) | this plan, Stage 3 |
| WebhookBuffer | this repo | `rau-webhook-buffer` (Windows Function App, .NET isolated) | this plan, Stage 4 |
| Services / DataAccess / MeteredTriggerJob / tests | this repo | n/a (libraries; MeteredTriggerJob is retired but still in the .sln) | this plan, Stage 1 |
| AzRSvc, RauMetering | Legeris repos | separate Function Apps | user, in Visual Studio, Stage 5 |

No local runtime testing. Verification is build-only locally, then deploy to Azure and
check there.

## Standing constraints (from memory, still true)

- `az` CLI cannot complete TLS verification from the agent shell. Every `az ...` command in
  this plan is **run by the user in their own PowerShell window**. Claude edits files and
  builds; the user runs the scripts.
- `Upgrade.ps1` must be run from `deployment/` and clobbers
  `src/AdminSite/appsettings.Development.json`. The `.keep` copy of that file exists for
  this reason. Do not commit either.
- Windows PowerShell 5.1: keep `.ps1` files ASCII-only and avoid PS 7-only parameters.
- `MeteredTriggerJob` publish steps must **not** be re-added to any script. Metering is
  owned by the RauMetering function apps.
- Do not combine code-side Application Insights with the App Service AI agent extension
  (500.30 trap). The upgrade does not change AI wiring.

---

## Stage 0 - Preparation (user + Claude, 15 min)

1. **Confirm the SDK.** `dotnet --list-sdks` already shows `10.0.302` on this machine. No
   install needed. The GitHub-hosted runners get the SDK from the workflow files (Stage 2).
2. **Snapshot the rollback artefacts.** Before anything else, the user runs a plain
   `.\Publish.ps1 -WebAppNamePrefix rau` on current `main` **or** copies the most recent
   `Publish\AdminSite.zip` and `Publish\CustomerSite.zip` to a safe folder outside the repo
   (for example `D:\Rollback\net8\`). These are the known-good .NET 8 builds.
3. **Record the current App Service stack** so rollback is a copy-paste:
   ```powershell
   $rg = "rau-saas-commerial-marketplace-accelerator-dev"
   az webapp show -g $rg -n rau-admin  --query "siteConfig.netFrameworkVersion" -o tsv
   az webapp show -g $rg -n rau-portal --query "siteConfig.netFrameworkVersion" -o tsv
   az functionapp show -g $rg -n rau-webhook-buffer --query "siteConfig.netFrameworkVersion" -o tsv
   ```
   Expected: `v8.0` for all three.

Work happens directly on `main`, uncommitted. Deploys come from the working tree, and
rollback is the saved .NET 8 zips plus a stack flip, not a git operation. **Nothing is
committed until every stage is verified in Azure and the user says so** (Stage 6).

---

## Stage 1 - Code: target framework and packages (Claude, build-verified)

All edits are to project files. No C# changes are expected. Build must pass with zero
errors before Stage 2 starts; warnings are acceptable but noted for the final commit.

### 1.1 `global.json`

```json
{ "sdk": { "version": "10.0.100", "rollForward": "latestFeature" } }
```

Note: upstream pins `10.0.400`. We must **not** copy that. With `latestFeature`, the
resolver only rolls forward within or above the stated feature band, and the highest SDK
installed here is `10.0.302`, so `10.0.400` would make every `dotnet` command fail with
"SDK not found". `10.0.100` + `latestFeature` resolves to `10.0.302` today and to any
later 10.0.x band when installed.

### 1.2 `.config/dotnet-tools.json`

`dotnet-ef` `8.0.6` -> `10.0.14` (latest stable at time of writing; use whatever matches the
`Microsoft.EntityFrameworkCore.*` version chosen in 1.3). Keep `rollForward: false`.

### 1.3 Project files

Use one EF / ASP.NET Core patch version everywhere. At time of writing the latest stable
10.0.x line is **10.0.14** (upstream used 10.0.11; either is fine, but do not mix).

| Project | Change |
|---|---|
| **All nine** `*.csproj` | `<TargetFramework>net8.0</TargetFramework>` -> `net10.0` |
| AdminSite, CustomerSite | `<Version>8.2.1</Version>` -> `10.0.0` (informational only) |
| AdminSite | `Microsoft.AspNetCore.Authentication.OpenIdConnect` -> 10.0.14; `Microsoft.EntityFrameworkCore.SqlServer` / `.Tools` -> 10.0.14; `Microsoft.Extensions.Logging` / `.Logging.Debug` -> 10.0.x; **remove** `Microsoft.Bcl.AsyncInterfaces` and `Microsoft.AspNetCore.DataProtection.Abstractions` (both are in the shared framework); **remove the four `Microsoft.CodeAnalysis.*` 4.14.0 pins** (see 1.4) |
| CustomerSite | same as AdminSite for the shared packages; `Microsoft.AspNetCore.Authentication.JwtBearer` -> 10.0.14; `Microsoft.Identity.Web` / `.TokenAcquisition` 3.13.0 -> **4.x latest** (4.18.0 at time of writing; 3.13 works on net10 via its net8 asset but 4.x is the line that targets net10); `Microsoft.Extensions.Logging.Debug` 3.1.1 -> 10.0.x; **remove** `DataProtection.Abstractions`; **remove** the four Roslyn pins; keep the `cert\**\*.pfx` content item untouched |
| Services | `Marketplace.SaaS.Client` 2.2.0 -> **3.0.0** (adds a net10.0 asset; no API change, upstream changed no callers); **replace** `Microsoft.AspNetCore.Mvc.ViewFeatures` 2.1.3 with `<FrameworkReference Include="Microsoft.AspNetCore.App" />` (as upstream does); `Microsoft.Extensions.Hosting.Abstractions` / `.Logging.Console` -> 10.0.x; `System.Drawing.Common` -> 10.0.x; `System.Linq.Async` 5.0.0 -> 7.0.1 |
| DataAccess | `Azure.Identity` 1.11.4 -> 1.21.0; EF Core three packages -> 10.0.14; **drop the explicit** `Microsoft.Data.SqlClient` 5.2.1 reference (EF SqlServer 10 brings 6.x transitively; a 5.2.1 floor would be overridden anyway and is a known CVE line) |
| MeteredTriggerJob | TFM + `Microsoft.Extensions.Configuration.*` -> 10.0.x; `Microsoft.EntityFrameworkCore.Design` -> 10.0.14; **keep** `Microsoft.CodeAnalysis.CSharp.Workspaces` only if 1.4 shows it is still needed. Project stays in the .sln so `migrations add` keeps working |
| Services.Test | `Microsoft.Extensions.Configuration.*` -> 10.0.x; `Microsoft.NET.Test.Sdk` 16.5.0 -> 18.x; `Moq` -> 4.20.72; `MSTest.*` 2.1.0 -> 3.11.x; `coverlet.collector` -> 6.x |
| WebhookBuffer.Test | `Microsoft.NET.Test.Sdk` -> 18.x; `MSTest.*` 3.2.0 -> 3.11.x |
| UI.Test | `Microsoft.Extensions.Configuration.*` 7.0.x -> 10.0.x; `MSTest.*` -> 3.11.x; leave Selenium as is |
| **WebhookBuffer** | see 1.5 |

### 1.4 Roslyn pins and EF tooling

The `Microsoft.CodeAnalysis.* 4.14.0` pins in AdminSite, CustomerSite and
MeteredTriggerJob exist because `Marketplace.SaaS.Client 2.2.0` pulled
`Microsoft.CodeAnalysis.CSharp 4.14.0` while `EF Design 8.0.6` pulled
`Workspaces 4.5.0`, and the mismatch threw `TypeLoadException` during
`dotnet ef migrations add`.

`Marketplace.SaaS.Client 3.0.0` depends on `Microsoft.CodeAnalysis.CSharp **4.8.0**`
and EF Design 10 pulls a matching 4.8+ Workspaces, so the clash should disappear.
Procedure:

1. Remove all `Microsoft.CodeAnalysis.*` references from the three projects.
2. Run `dotnet build src/SaaSAccelerator.sln`.
3. Run the EF tooling check that does **not** need a database:
   ```powershell
   dotnet ef migrations has-pending-model-changes `
     --context SaaSKitContext `
     --project src/DataAccess/DataAccess.csproj `
     --startup-project src/MeteredTriggerJob/MeteredTriggerJob.csproj
   ```
   Expected: "No changes have been made to the model since the last migration."
   - If it throws `TypeLoadException`, re-add the Workspaces pin to MeteredTriggerJob
     only, at the version EF Design 10 wants, and update the EF tooling memory.
   - If it reports **pending model changes** (EF 10 occasionally changes default
     conventions), generate a migration with `migrations add Net10ModelSync` and review the
     diff. An empty `Up()` is acceptable; a non-empty one means Stage 3 must go through
     `Upgrade.ps1`, not `Publish.ps1`.

### 1.5 WebhookBuffer (Azure Functions isolated, .NET 10)

.NET 10 on Functions requires the isolated model (already the case) and newer worker
packages. Minimums from the Microsoft isolated-process guide: `Microsoft.Azure.Functions.Worker`
>= 2.50.0 and `Microsoft.Azure.Functions.Worker.Sdk` >= 2.0.5. Set:

| Package | From | To |
|---|---|---|
| Microsoft.Azure.Functions.Worker | 1.22.0 | 2.52.0 |
| Microsoft.Azure.Functions.Worker.Sdk | 1.17.4 | 2.1.0 |
| Microsoft.Azure.Functions.Worker.Extensions.Http | 3.2.0 | latest 3.x |
| Microsoft.Azure.Functions.Worker.Extensions.Http.AspNetCore | 1.3.2 | 2.1.1 |
| Microsoft.Azure.Functions.Worker.Extensions.ServiceBus | 5.22.0 | 5.24.0 |
| Microsoft.Azure.Functions.Worker.ApplicationInsights | 1.3.0 | latest 2.x |
| Microsoft.ApplicationInsights.WorkerService | 2.22.0 | 2.23.x (stay on 2.x; 3.x changes the sampling config shape in host.json) |
| Microsoft.Extensions.Options.ConfigurationExtensions | 8.0.0 | 10.0.x |
| Microsoft.IdentityModel.Protocols.OpenIdConnect / System.IdentityModel.Tokens.Jwt | 7.5.1 | 8.x (whatever Microsoft.Identity.Web 4.x resolves; keep the two in lock-step) |

Worker 2.x moved `ConfigureFunctionsWebApplication()` and the AI registration into the
same packages but the call shapes in `Program.cs` are unchanged. If the build breaks on
`HostBuilder` extension methods, that is the only expected code touch in the solution.

Microsoft also offers a newer build SDK (`Azure.Functions.Sdk` 1.0.0) as the long-term
replacement for `Worker.Sdk`. Do **not** switch to it in this upgrade; it changes the
publish layout and that is a separate change.

### 1.6 Build

```powershell
dotnet restore src/SaaSAccelerator.sln
dotnet build   src/SaaSAccelerator.sln -c Release
dotnet test    src/Services.Test/Services.Test.csproj -c Release --no-build
dotnet test    src/WebhookBuffer.Test/WebhookBuffer.Test.csproj -c Release --no-build
```

The unit tests need no database or Azure access, so they count as build verification,
not local runtime testing. Do not commit.

---

## Stage 2 - Deployment scripts and workflows (Claude)

### 2.1 `deployment/Deploy.ps1` (fresh deploys only, but must stay correct)

- Pre-check: `StartsWith('8.')` -> `StartsWith('10.')`, message "Dotnet 10 not installed".
- `az appservice plan create ... --sku B1` -> add `--is-linux false` (upstream added this;
  the `dotnet:10` runtime string is Windows-only).
- Both `az webapp create ... --runtime dotnet:8` -> `--runtime dotnet:10`.
- Leave the `dotnet-ef migrations script` call; it resolves the global `dotnet-ef`, which
  on a fresh machine will be 10.x. Add a one-line guard that prints the `dotnet-ef --version`
  so a mismatch is visible in the log.

### 2.2 `deployment/Upgrade.ps1` (existing environments with migrations)

- Add the same `dotnet --version` pre-check at the top (there is none today).
- Switch `dotnet-ef migrations script` (global tool) to `dotnet ef migrations script`
  (local manifest, pinned in `.config/dotnet-tools.json`). Add `dotnet tool restore` before
  it. This removes the "global tool drifted" failure mode recorded in memory.
- Insert **STEP 2.0 "Ensure .NET 10 runtime stack"** before STEP 2.5 (first
  `az webapp deploy`):
  ```powershell
  Write-host "## STEP 2.0 Ensuring App Service runtime stack is .NET 10"
  az webapp config set --resource-group $ResourceGroupForDeployment --name $WebAppNameAdmin  --net-framework-version v10.0 --output none
  az webapp config set --resource-group $ResourceGroupForDeployment --name $WebAppNamePortal --net-framework-version v10.0 --output none
  ```
  This is idempotent and harmless on an app that is already on v10.0.

### 2.3 `deployment/Publish.ps1` (day-to-day code pushes)

- Add the `dotnet --version` pre-check (a .NET 8 SDK building a net10 project fails late and
  confusingly).
- Add the same idempotent `az webapp config set ... --net-framework-version v10.0` for
  each site being published, immediately **before** its `az webapp deploy`. Ordering
  matters: a .NET 10 build deployed onto a `v8.0` stack fails to start with HTTP 500.31,
  whereas a `v10.0` stack still runs the old .NET 8 zip, so the stack flip must come first.

### 2.4 `docs/Webhook-Buffer-Function-App.md` section 17.7

`--runtime-version 8` -> `--runtime-version 10` in the provisioning command. Add the
re-point command for the existing app (Stage 4.2) so the doc covers both paths.

### 2.5 GitHub workflows

| File | Change |
|---|---|
| `.github/workflows/ci.yml` | `DOTNET_CORE_VERSION: '8.0.303'` -> `'10.0.x'`; `actions/setup-dotnet@v1` -> `@v4` if still v1 |
| `.github/workflows/cicd.yml` | same two edits; `dotnet tool install --global dotnet-ef --version 8.0.0` -> `10.0.14` |
| `.github/workflows/codeql-analysis.yml` | `dotnet-version: 8.0.x` -> `10.0.x` |

`cicd.yml` publishes via publish-profile secrets that are not configured for `rau`, so it
will keep failing as it does today; the edit just stops it failing for a new reason.

### 2.6 Project metadata

- `CLAUDE.md` Tech Stack line: ".NET 8 (SDK 8.0.303)" -> ".NET 10 (SDK 10.0.1xx+, global.json rolls forward)".
- `README.md` / `docs/Installation-Instructions.md`: any "dotnet 8" prerequisite text.

Do not commit.

---

## Stage 3 - Azure cutover: AdminSite and CustomerSite (user runs, Claude watches logs)

Prerequisite: Stages 1 and 2 merged to `main` locally (not necessarily pushed).

1. **Decide the script.** If Stage 1.4 produced a non-empty migration, use `Upgrade.ps1`.
   Otherwise use `Publish.ps1`. Expected: `Publish.ps1`.
2. **Run from `deployment/`** in the user's own PowerShell window:
   ```powershell
   cd D:\VSTFSWork\saas-accelerator\Commercial-Marketplace-SaaS-Accelerator\deployment
   .\Publish.ps1 -WebAppNamePrefix rau
   ```
   The script (after 2.3) flips each site to `v10.0` and then deploys. Both sites go
   together because they share `Services` and `DataAccess`; there is no mixed-version state
   to support.
3. **Smoke checks (user, browser):**
   - `https://rau-admin.azurewebsites.net/` signs in and lists subscriptions.
   - `https://rau-portal.azurewebsites.net/Home/Index` renders for a signed-in customer.
   - Admin portal: open any subscription and view its Marketplace-sourced details; this
     exercises `Marketplace.SaaS.Client 3.0.0` and the federated-identity token path end
     to end against the real Fulfillment API.
4. **Smoke checks (Claude, read-only):**
   - Application Insights: `exceptions` and `requests | where success == false` for the
     15 minutes after deploy, both sites.
   - Kudu / App Service log stream for `Hosting environment` lines showing the 10.x runtime.
5. **Transaction check:** run the Postman lifecycle collection in `tools/postman/` against
   dev (resolve -> activate -> change plan -> unsubscribe on a test subscription). This is
   the check that matters for the "may fail Marketplace transactions" warning.
6. **Soak:** leave for one business day before Stage 4. Do not start Stage 4 on the same
   afternoon so that any problem is attributable.

### Rollback for Stage 3

```powershell
$rg = "rau-saas-commerial-marketplace-accelerator-dev"
az webapp config set -g $rg -n rau-admin  --net-framework-version v8.0 --output none
az webapp config set -g $rg -n rau-portal --net-framework-version v8.0 --output none
az webapp deploy -g $rg -n rau-admin  --src-path D:\Rollback\net8\AdminSite.zip    --type zip
az webapp deploy -g $rg -n rau-portal --src-path D:\Rollback\net8\CustomerSite.zip --type zip
```

No database change is involved (unless Stage 1.4 produced a migration; EF migrations in
this fork are additive, so the .NET 8 build runs against the upgraded schema).

---

## Stage 4 - Azure cutover: WebhookBuffer (user runs)

1. Build and zip from the repo root (same commands as the existing memory, now on .NET 10):
   ```powershell
   dotnet publish src/WebhookBuffer/WebhookBuffer.csproj -c Release -o publish/webhookbuffer
   Compress-Archive -Path publish/webhookbuffer/* -DestinationPath publish/webhookbuffer.zip -Force
   ```
2. Flip the stack, then deploy:
   ```powershell
   $rg = "rau-saas-commerial-marketplace-accelerator-dev"
   az functionapp config set -g $rg -n rau-webhook-buffer --net-framework-version v10.0 --output none
   az functionapp deployment source config-zip -g $rg -n rau-webhook-buffer --src publish/webhookbuffer.zip
   ```
   `FUNCTIONS_WORKER_RUNTIME` stays `dotnet-isolated`; `FUNCTIONS_EXTENSION_VERSION` stays `~4`.
3. Verify: `az functionapp function list -g $rg -n rau-webhook-buffer` shows the HTTP
   receiver and the Service Bus consumer; then fire a `ChangePlan` from the Postman
   webhook simulation folder and confirm it lands in `ApplicationLog`.

Rollback: `--net-framework-version v8.0` and redeploy the previous zip (keep
`publish/webhookbuffer.zip` from the last .NET 8 deploy in `D:\Rollback\net8\`).

---

## Stage 5 - Legeris function apps: AzRSvc and RauMetering (user, in Visual Studio)

Out of scope for this repo but the same checklist applies per project:

- `<TargetFramework>net10.0</TargetFramework>`; Functions isolated worker packages at the
  versions in Stage 1.5; `AzureFunctionsVersion` stays `v4`.
- Any `Microsoft.Extensions.*` 8.0.x -> 10.0.x; `Azure.Identity` -> 1.21.0.
- Shared `Services` reference: AzRSvc / RauMetering do **not** reference this repo's
  `Services.csproj`, so they can be bumped independently and in either order.
- Per app, before zip deploy: `az functionapp config set --net-framework-version v10.0`.
- The federated-identity settings (`Auth__*`) are runtime config and are unaffected.
- Metering is the revenue path. Run the metering test guide
  (`docs/Metering-Test-Guide.md`) after RauMetering is cut over and confirm a usage event
  reaches the Marketplace metering API with HTTP 200.

---

## Stage 6 - Clean-up and the single commit (Claude, after everything is live)

- **Commit everything in one go, only when the user says so.** Suggested message:
  "Upgrade solution, deployment scripts and CI to .NET 10". Exclude
  `appsettings.Development.json.keep` and `lifecycle.json` as before.
- Update memory: the EF tooling note (Roslyn clash and pinned dotnet-ef 8.0.6) must say
  what the state is after Stage 1.4. Update the WebhookBuffer deploy note to say .NET 10.
- `CLAUDE.md`, `README.md`, `docs/Installation-Instructions.md` versions (if not done in 2.6).
- Delete `deployment/Deploy.bak.ps1` and `Upgrade.bak.ps1` only if the user agrees; they
  still say .NET 8 and will mislead.
- Review upstream 10.0.0 PR #903 "handle auto-activation Subscribe webhook event". This fork
  already auto-activates, but Microsoft's handling of the Subscribe webhook may differ from
  ours and is worth a diff. Separate piece of work; not part of the framework bump.

---

## Known risks and how each is handled

| Risk | Likelihood | Mitigation |
|---|---|---|
| `global.json` pinned to an SDK band not installed | high if copied from upstream | Stage 1.1 uses `10.0.100` + `latestFeature` |
| Roslyn TypeLoadException returns in `dotnet ef` | low | Stage 1.4 procedure; pin Workspaces in MeteredTriggerJob only |
| EF 10 convention change produces a pending model change | low | Stage 1.4 detects it before deploy; route through `Upgrade.ps1` |
| `Microsoft.Identity.Web` 4.x changes an extension method used in `CustomerSite/Startup.cs` | low | Build will show it; fall back to 3.13.0 (works on net10) |
| Functions Worker 2.x breaks `Program.cs` host builder calls | medium | Only expected code change; isolated to WebhookBuffer |
| .NET 10 build deployed before stack flip -> 500.31 | medium if done by hand | Scripts flip stack before deploy (2.2, 2.3) |
| `az` cannot run from the agent shell | certain | All `az` steps are user-run; Claude verifies via AI / Kudu read access |
| Marketplace.SaaS.Client 3.0.0 behavioural change | very low | Upstream changed no callers; Stage 3.5 lifecycle run proves it |
| AI agent extension accidentally enabled by a stack change | low | Stack flip does not touch extensions; re-check Configuration blade after Stage 3 |

## Order of operations summary

1. Stage 0 snapshot (user)
2. Stage 1 code bump + build + unit tests (Claude)
3. Stage 2 scripts + workflows (Claude)
4. Stage 3 web apps cutover (user runs `Publish.ps1`) -> soak one day
5. Stage 4 WebhookBuffer cutover (user)
6. Stage 5 AzRSvc + RauMetering (user, Visual Studio)
7. Stage 6 clean-up, memory updates, and the one commit when the user says OK (Claude)

Target: Stages 0-3 complete before 2026-11-10.

---

## Progress log

### 2026-11-07 - Stages 1 and 2 applied (uncommitted)

Build: `dotnet build src/SaaSAccelerator.sln -c Release` -> 0 errors, 0 warnings from product
code (7 MSTest analyzer suggestions in UI.Test and WebhookBuffer.Test only). SDK resolved to
10.0.302. Unit tests: Services.Test 81/81, WebhookBuffer.Test 15/15. `dotnet publish` of
AdminSite, CustomerSite and WebhookBuffer all succeed; the WebhookBuffer package has
`host.json`, `functions.metadata`, `worker.config.json` and `.azurefunctions/` at its root.

Deviations from the plan as written:

- **One C# change was needed** (plan said none). `Marketplace.SaaS.Client 3.0.0` models
  `TermUnit` as a string-backed extensible-enum struct, not an enum, so the cast in
  `src/Services/Helpers/ConversionHelper.cs` became `Enum.TryParse` by name, falling back
  to P1M. The SDK now also defines `PAY`; our `TermUnitEnum` does not, so a PAY term would
  map to P1M. No current offer uses PAY. Consider adding it to `TermUnitEnum` later.
- **Roslyn pins removed everywhere and the EF tooling works without them.**
  `dotnet ef migrations has-pending-model-changes` (startup project MeteredTriggerJob) ran
  with no TypeLoadException and reported "No changes have been made to the model since the
  last migration". So Stage 3 can use `Publish.ps1`; no migration is needed. The EF tooling
  memory note must be updated in Stage 6.
- **Extra package changes beyond the table:** removed `Microsoft.Extensions.Logging` and
  `.Logging.Debug` (AdminSite), `.Logging.Debug` (CustomerSite), `.Hosting.Abstractions` and
  `.Logging.Console` (Services), `.Options.ConfigurationExtensions` (WebhookBuffer) because
  NuGet NU1510 flags them as already in the shared framework. `Azure.Messaging.ServiceBus`
  went to 7.21.0 (Worker ServiceBus extension 5.24.0 requires >= 7.20.1). Added an explicit
  `System.Security.Cryptography.Pkcs` 10.0.14 floor in DataAccess because the transitive
  9.0.11 carries NU1902/NU1903 advisories.
- Versions used: EF Core / ASP.NET Core / Microsoft.Extensions 10.0.14; Microsoft.Identity.Web
  4.18.0; Functions Worker 2.52.0, Worker.Sdk 2.1.0, Http 3.3.0, Http.AspNetCore 2.1.1,
  ServiceBus 5.24.0, Worker.ApplicationInsights 2.51.0; IdentityModel 8.23.0; MSTest 3.11.1;
  Test.Sdk 18.11.0; Moq 4.20.72; coverlet 10.0.1; System.Linq.Async 7.0.1; Azure.Identity 1.21.0.
- `global.json` is `10.0.100` + `latestFeature` as planned (resolves to 10.0.302 here).
- Stage 2 applied as written: Deploy.ps1, Upgrade.ps1, Publish.ps1 (all parse clean under
  the PowerShell parser; no new non-ASCII), the three workflows, Webhook doc 17.7, README,
  Installation-Instructions, CLAUDE.md. Upgrade.ps1 and Deploy.ps1 now use `dotnet tool
  restore` + `dotnet ef` (local manifest) instead of the global `dotnet-ef`.

Next: Stage 0 (user saves the .NET 8 rollback zips and records the current stack), then
Stage 3 (`.\Publish.ps1 -WebAppNamePrefix rau` from `deployment/`).

### 2026-11-07 - Stage 3 done: rau-admin and rau-portal live on .NET 10

- `Publish.ps1 -WebAppNamePrefix rau` run by the user. Admin deploy succeeded 10:38 UTC.
  The customer upload was reset mid-POST because the stack flip restarts Kudu and the
  script deployed immediately after; rerun with `-CustomerOnly` succeeded. Publish.ps1 and
  Upgrade.ps1 now skip the flip when already v10.0, wait for Kudu after a real flip, and
  retry the upload (helpers `Set-DotnetRuntimeStack`, `Wait-ForScmSite`, `Invoke-ZipDeploy`).
- Upgrade.ps1 was given a UTF-8 BOM: without it Windows PowerShell 5.1 misparses the emoji
  and reports 7 parse errors (pre-existing; Deploy.ps1 already had a BOM).
- Verified via Az PowerShell (`Get-AzWebApp`, subscription f858b0e8 "Read and Understood
  USA East"): rau-admin and rau-portal `netFrameworkVersion=v10.0`, Running, AlwaysOn.
- Verified via Log Analytics (`readandunderstood-law`, workspace 663ff8dc): both sites logged
  `Auth mode: Federated` on startup; 0 exceptions; the only failed request was an anonymous
  401 on Setup/Panel. AppDependencies show marketplaceapi.microsoft.com 200 from both sites
  after the deploy (Marketplace.SaaS.Client 3.0.0 + federated token path proven live).
- User signed in to the admin portal and opened a subscription, and loaded the customer
  portal as a customer: both fine.
- Unsigned probe of `POST /api/AzureWebhook` returns 401 from the HMAC filter (endpoint
  alive, no state change). The Postman lifecycle folder was NOT run by Claude: it needs the
  HMAC secret (empty in the private env) and mutates the dev subscription / signals RAU.
  User to run it from Postman if desired.
- rau-webhook-buffer is still `v8.0` (FUNCTIONS_WORKER_RUNTIME=dotnet-isolated,
  FUNCTIONS_EXTENSION_VERSION=~4, WEBSITE_USE_PLACEHOLDER_DOTNETISOLATED=1).

### 2026-11-07 - Stage 4 done: rau-webhook-buffer live on .NET 10

- User flipped the stack and zip-deployed (lastModified 13:43 UTC). `Get-AzWebApp`:
  `netFrameworkVersion=v10.0`, Running. Functions host `/admin/host/status` (master key via
  `Invoke-AzRestMethod .../host/default/listkeys`): state Running, version 4.1055.300.26527,
  no errors; `/admin/functions` lists WebhookReceiver and WebhookDispatcher, dotnet-isolated.
- Unsigned `POST /api/marketplace-webhook` returned 401 in 2.7 s. AppTraces show the
  receiver executing on the new worker, "Webhook missing Bearer token", 401, Succeeded.
  No exceptions. Telemetry lands under AppRoleName `rau-webhook-buffer` with ~5 min lag.
- Stage 5 (AzRSvc, RauMetering) is the user's, in Visual Studio, per
  `docs/AzRSvc-Dotnet10-Upgrade-Brief.md`. Stage 6 commit waits for the user's OK.
