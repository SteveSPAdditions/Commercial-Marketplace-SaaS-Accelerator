# Marketplace API authentication — federated identity (Auth:Mode)

**Created:** 19 October 2026, UK local time

The three hosts in this repo that call the Marketplace Fulfillment / Metered Billing APIs
(`rau-admin` AdminSite, `rau-portal` CustomerSite, and the MeteredTriggerJob web job inside the
admin App Service) can authenticate as the fulfilment app registration in one of two ways,
selected by configuration — no rebuild:

| `Auth:Mode` | Credential |
|---|---|
| absent / `Certificate` (default) | the pre-existing client secret (`SaaSApiConfiguration:ClientSecret`), unchanged |
| `Federated` | the App Service's **user-assigned managed identity**, presented to Entra as a federated credential on the fulfilment app registration — no secret anywhere |

## Configuration keys

Read by `src\Services\Utilities\AppOnlyCredentialFactory.cs` (a manually-synced duplicate of the
factory in the main TFVC repo), precedence: environment variable (`Auth__Mode` and `Auth:Mode`
forms both accepted) → `IConfiguration` → legacy key → default.

| Key | Value |
|---|---|
| `Auth:Mode` | `Certificate` (default) \| `Federated` |
| `Auth:ManagedIdentityClientId` | client id of the user-assigned managed identity (required in Federated mode here) |
| `Auth:FulfilmentAppId` | fulfilment app registration id; falls back to `SaaSApiConfiguration:ClientId` |

On App Service these are application settings written in double-underscore form
(`Auth__Mode`), like the existing `SaaSApiConfiguration__*` settings in `deployment\Deploy.ps1`.

## Startup line

Each host logs one line at startup — the first thing to check during an incident:

```
Auth mode: Federated (identity 7b2a…c1, fulfilment=252c…38)
Auth mode: Certificate (legacy client secret, fulfilment=252c…38)
```

In Federated mode a host without a managed-identity endpoint **fails fast at startup** with an
`InvalidOperationException` naming `IDENTITY_ENDPOINT` — rollback is flipping `Auth__Mode` back
to `Certificate` (the App Service restarts automatically on a setting change).

## Azure-side prerequisites, rollout and rollback

Scripted by `deployment\Enable-FederatedIdentity-Accelerator.ps1` (stages `Identity`, `Federate`,
`Settings`, `Cutover`, `Verify`, `Rollback`): user-assigned identity creation and assignment to
`rau-admin` and `rau-portal`, the federated identity credential on the fulfilment app registration,
and the `Auth__*` app settings. Run it from your own terminal, one stage at a time.

The overall plan is *SP Additions Federated Identity Rollout Plan v1 draft*. The Legeris-side
scripts (`Enable-FederatedIdentity-DEV.ps1`, `-CA`, `-USA`) target the R&U web app and
function app, not the accelerator, and live in the user's Downloads folder; they were never
checked in.

**Fresh deployments** (`deployment\Deploy.ps1`) now do all of this in one pass: create the
user-assigned identity `<prefix>-identity`, add the federated credential to the fulfilment app
registration, assign the identity to both App Services alongside the system identity, and write
`Auth__Mode=Federated`, `Auth__ManagedIdentityClientId` and `Auth__FulfilmentAppId`. If the
credential cannot be added, the deploy falls back to `Auth__Mode=Certificate` and says so; run the
`Federate` and `Cutover` stages of the rollout script afterwards. `Publish.ps1` only ships code and
never touches app settings.

All live regions and dev have run in Federated mode since late October 2026.

Local development has no managed identity: leave `Auth:Mode` absent and the client-secret path
runs exactly as before (user secrets / `appsettings.Development.json`).
