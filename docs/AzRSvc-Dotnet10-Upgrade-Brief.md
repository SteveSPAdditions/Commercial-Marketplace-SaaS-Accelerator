# Brief: Upgrade ReadAndUnderstoodAzRSvc to .NET 10

For: Claude in Visual Studio, working in `D:\VSTFSWork\Legeris for SharePoint\ReadAndUnderstoodAzRSvc`.
Written 2026-11-07. Companion to `docs/Dotnet10-Upgrade-Plan.md` in the SaaS Accelerator repo
(Stage 5 there), but this brief is self-contained.

## Goal

Retarget the AzRSvc Azure Functions app from `net8.0` to `net10.0` and roll it out to the four
live regional Function Apps. .NET 8 support ends 2026-11-10. Build must pass in Visual Studio;
there is no local runtime testing. Verification is on Azure, Dev region first.

## Hard rules

- **Do not check anything in to TFS** until the user says so. The project is source-controlled
  by TFS (`SccProjectName=SAK`), not git. Pending edits are fine; check-in is the user's call.
- **Do not change any linked source file** (`..\Legeris.Office365.ServiceInterface\...`,
  `..\Legeris.Office365.ServiceModel\...`, `..\Legeris.Shared.Office365\...`,
  `..\Settings.Shared.Common\...`). They are also compiled into .NET Framework projects. The
  .NET 10 SDK defaults to C# 14; if a linked file needs an edit to compile, stop and report
  rather than introducing syntax the Framework projects cannot use.
- **Do not bump ServiceStack past 8.x.** The licence key registered in `Program.cs` is tied to
  the major version purchased. `ServiceStack.OrmLite.SqlServer.Data 8.2.2` targets net8.0 and
  runs on net10 unchanged.
- **Do not change `host.json` sampling or logging.** Keep `Microsoft.ApplicationInsights.WorkerService`
  on the 2.x line (3.x changes the host.json sampling shape).
- `az` commands run in the user's own terminal, not from Claude's shell (TLS interception
  breaks the agent shell's az calls).
- The federated identity settings (`Auth__*`, `MarketplaceFulfillment*`) are runtime config
  and must not be touched.

## Step 1 - Project file (`ReadAndUnderstoodAzRSvc.csproj`)

### Target framework

`<TargetFramework>net8.0</TargetFramework>` -> `net10.0`. `AzureFunctionsVersion` stays `v4`.
`ImplicitUsings`, `Nullable`, the `ExecutionContext` alias and the `Configurations` list are
unchanged.

### Packages

| Package | Now | Change to | Why |
|---|---|---|---|
| Microsoft.Azure.Functions.Worker | 1.22.0 | **2.52.0** | .NET 10 needs Worker >= 2.50.0 |
| Microsoft.Azure.Functions.Worker.Sdk | 1.17.0 | **2.1.0** | .NET 10 needs Worker.Sdk >= 2.0.5 |
| Microsoft.Azure.Functions.Worker.Extensions.Http | 3.2.0 | latest 3.x | companion to Worker 2.x |
| Microsoft.Azure.Functions.Worker.Extensions.Http.AspNetCore | 1.3.1 | **2.1.1** | companion to Worker 2.x |
| Microsoft.Azure.Functions.Worker.ApplicationInsights | 1.2.0 | latest 2.x | companion to Worker 2.x |
| Microsoft.Azure.Functions.Extensions | 1.1.0 | **remove** | this is the **in-process** model package; unused by an isolated app and the in-process model is also retired on 2026-11-10 |
| Microsoft.Extensions.* (Configuration.*, DependencyInjection, Logging.*) | 9.0.7 | **10.0.x** (one patch version for all) | match the runtime |
| Microsoft.Bcl.AsyncInterfaces | 10.0.3 | remove if build passes without it, else leave | part of the shared framework on net10 |
| Microsoft.Extensions.Logging.ApplicationInsights | 2.23.0 | leave | 2.x line |
| Microsoft.ApplicationInsights.WorkerService | 2.23.0 | leave | 2.x line, see hard rules |
| Azure.Identity | 1.14.2 | 1.21.0 | current; also what Marketplace client code expects |
| Azure.Storage.Common / Azure.Storage.Queues | 12.26.0 / 12.25.0 | leave or latest 12.x | no net10 dependency |
| Microsoft.Graph | 5.87.0 | leave | netstandard2.0 asset, unaffected |
| PnP.Framework | 1.18.0 | leave | has a net8.0 asset that runs on net10; a bump is a separate decision |
| ServiceStack.OrmLite.SqlServer.Data | 8.2.2 | **leave** | licence, see hard rules |
| Newtonsoft.Json, System.Threading.Tasks.Extensions | | leave | |

Do **not** switch to the newer `Azure.Functions.Sdk` build package. It changes the publish
layout that `publish-azrsvc-runfrompackage.ps1` validates (`host.json` and `.azurefunctions`
at the zip root). That migration is a separate piece of work.

## Step 2 - Code

Expected code changes: **none**. `Program.cs` already uses the Worker 2.x-compatible shapes
(`ConfigureFunctionsWebApplication()`, `AddApplicationInsightsTelemetryWorkerService()`,
`ConfigureFunctionsApplicationInsights()`). If the build reports a missing extension method on
`HostBuilder` after the Worker bump, that is the only place a change is expected; report it
before changing it.

Bump `BuildInfo.BuildNumber` in `BuildInfo.cs` to today's build (format `1.yyyy.MMdd.HHmm`).
The startup log line `AzRSvc build {BuildNumber} starting, region {Region}` is how the
rollout is verified in Application Insights, so this must be a new value.

Update the comment in `publish-azrsvc-runfrompackage.ps1` that says ".NET 8 isolated
Functions app" to say .NET 10. No functional change to the script.

## Step 3 - Build

In Visual Studio: Rebuild Solution for configuration `Release` and again for
`Release Dev Azure-PR` (the Dev region uses that configuration). Zero errors required. List
any new warnings in the report; nullable warnings from linked files are expected and are not
to be fixed here.

Also confirm `dotnet --version` from the project folder reports 10.x. There is no
`global.json` in this project; the machine's newest SDK (10.0.302 at time of writing) is used.

## Step 4 - Azure rollout, Dev first

Each Function App is Windows, Functions v4, `FUNCTIONS_WORKER_RUNTIME=dotnet-isolated`,
`WEBSITE_RUN_FROM_PACKAGE=1`. The only Azure change is the runtime stack version, and it
must be flipped **before** the new zip is deployed: a .NET 10 package on a `v8.0` stack
fails to start, whereas a `v10.0` stack still runs the existing .NET 8 package.

Region map (from the publish script):

| Region | Function App | Resource group | Subscription |
|---|---|---|---|
| Dev | readandunderstoodazrsvc-dev | PRDEV0825 | 04055030-8f85-4df6-940f-7ea3beffce96 |
| UK | readandunderstoodazrsvc-uk | UK_SOUTH_AzRSvc | 248527ea-af4c-4107-8d7d-e19600be2153 |
| Canada | readandunderstoodazrsvc-ca | CANADA_CENTRAL_AzRSvc | 921e7441-a90e-42e1-ba22-ccaa22377d8f |
| USA | readandunderstoodazrsvc-eusa | USA_EAST_AzRSvc | f858b0e8-2626-4664-bbff-01763915493a |

AU is retired; do not deploy to it.

Per region, the user runs:

```powershell
# 1. Record the current stack (expect v8.0) for rollback
az account set --subscription <Subscription>
az functionapp show -g <ResourceGroup> -n <FunctionApp> --query "siteConfig.netFrameworkVersion" -o tsv

# 2. Flip the stack
az functionapp config set -g <ResourceGroup> -n <FunctionApp> --net-framework-version v10.0 --output none

# 3. Build, zip, archive and deploy (the script switches subscription itself)
cd "D:\VSTFSWork\Legeris for SharePoint\ReadAndUnderstoodAzRSvc"
.\publish-azrsvc-runfrompackage.ps1 -Region <Region>
```

Order: **Dev**, verify, soak overnight. Then UK, Canada, USA, one at a time, verifying each.

## Step 5 - Verification per region

1. Application Insights for that region: the trace `AzRSvc build <new BuildNumber> starting`
   appears within two minutes of deploy, followed by the `AuthMode` line. No `exceptions`
   in the following 15 minutes.
2. `az functionapp function list -g <RG> -n <App> -o table` lists the same functions as
   before the deploy (compare with the Dev list taken first).
3. Functional: from a tenant in that region, open the Read and Understood setup page so
   `GetSetupState` runs, and open the Teams pending acknowledgements view. Both call AzRSvc.
4. `tests\local-jwt-smoke.ps1` against the region's `/api` base URL if it is set up for
   remote use; skip if it is local-only.

## Rollback per region

```powershell
az functionapp config set -g <ResourceGroup> -n <FunctionApp> --net-framework-version v8.0 --output none
az webapp deploy --ids /subscriptions/<Subscription>/resourceGroups/<ResourceGroup>/providers/Microsoft.Web/sites/<FunctionApp> `
  --src-path "deploy-archive\<Region>\azrsvc-<Region>-<previous timestamp>.zip" --type zip --restart true
```

The previous zips are already retained in `deploy-archive\<Region>\` (last 10 per region).
Confirm the most recent .NET 8 zip exists for each region **before** starting Step 4.

## Report back

When done, report: the final package table as applied, build warnings, the new
`BuildNumber`, which regions are live on v10.0, and anything in the hard rules that had to be
broken or could not be followed. Do not check in.
