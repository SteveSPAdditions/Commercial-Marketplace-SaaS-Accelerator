<#
.SYNOPSIS
    Staged rollout of a managed-identity federated credential for the SaaS Accelerator App Services.

.DESCRIPTION
    Accelerator counterpart of Enable-FederatedIdentity-DEV.ps1 (the Legeris/R&U script, kept in
    Downloads). Moves rau-admin and rau-portal (and the MeteredTriggerJob WebJob inside rau-admin)
    from SaaSApiConfiguration__ClientSecret to the App Service user-assigned managed identity,
    presented to Entra as a federated identity credential on the fulfilment app registration.
    See docs\Authentication-FederatedIdentity.md for the code side (Auth:Mode).

    Runs one stage at a time so each can be checked before the next. Every stage is idempotent;
    nothing here deletes a client secret.

    Stages (run in order):
      Identity   - create (or reuse) the user-assigned identity; assign it to both App Services
      Federate   - add a federated credential for that identity to the fulfilment app registration
      Settings   - write Auth__* app settings with Auth__Mode = Certificate (no behaviour change)
      Cutover    - flip Auth__Mode to Federated on both apps and restart
      Verify     - report identity, FIC, settings, and where to look for proof
      Rollback   - flip Auth__Mode back to Certificate and restart

.EXAMPLE
    .\Enable-FederatedIdentity-Accelerator.ps1 -Stage Identity
    .\Enable-FederatedIdentity-Accelerator.ps1 -Stage Federate
    .\Enable-FederatedIdentity-Accelerator.ps1 -Stage Settings
    # Publish.ps1 the build containing AppOnlyCredentialFactory (already in main), then:
    .\Enable-FederatedIdentity-Accelerator.ps1 -Stage Cutover
    .\Enable-FederatedIdentity-Accelerator.ps1 -Stage Verify

.NOTES
    Requires: Az.Accounts, Az.Resources, Az.ManagedServiceIdentity, Az.Websites; Azure CLI (identity assignment).
    Works on Windows PowerShell 5.1 and PowerShell 7.
    Entra role: Application Administrator (or Owner on the fulfilment app registration) for the Federate stage.
    Azure role: Contributor on the resource group.
    Run from your own terminal - the az CLI fails certificate verification inside the agent shell.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Identity', 'Federate', 'Settings', 'Cutover', 'Verify', 'Rollback')]
    [string] $Stage,

    # --- Accelerator dev environment ---
    [string] $Subscription    = 'Read and Understood USA East',
    [string] $ResourceGroup   = 'rau-saas-commerial-marketplace-accelerator-dev',
    [string] $Location        = 'eastus',
    [string] $WebAppNamePrefix = 'rau',
    [string] $IdentityName    = 'id-rau-accelerator',

    # --- App registrations (application/client IDs) ---
    [string] $FulfilmentAppId = '252c2797-3892-49c2-a5f5-43d2ab5f3538',   # rau-FulfillmentAppReg (SaaSApiConfiguration__ClientId)

    [string] $Audience        = 'api://AzureADTokenExchange'
)

$ErrorActionPreference = 'Stop'

$AdminAppName  = "$WebAppNamePrefix-admin"
$PortalAppName = "$WebAppNamePrefix-portal"
$WebApps       = @($AdminAppName, $PortalAppName)

# ---------------------------------------------------------------- helpers
function Write-Step { param([string]$Text) Write-Host "`n==> $Text" -ForegroundColor Cyan }
function Write-Ok   { param([string]$Text) Write-Host "    OK  $Text" -ForegroundColor Green }
function Write-Note { param([string]$Text) Write-Host "    --  $Text" -ForegroundColor Yellow }

function Connect-Context {
    $ctx = Get-AzContext
    if (-not $ctx) { Connect-AzAccount | Out-Null }
    Set-AzContext -Subscription $Subscription | Out-Null
    az account set --subscription $Subscription
    $script:TenantId = (Get-AzContext).Tenant.Id
    Write-Ok "Subscription '$Subscription', tenant $TenantId"
}

function Get-Identity {
    Get-AzUserAssignedIdentity -ResourceGroupName $ResourceGroup -Name $IdentityName -ErrorAction SilentlyContinue
}

function Get-AppObjectId {
    param([string]$ApplicationId)
    $app = Get-AzADApplication -ApplicationId $ApplicationId
    if (-not $app) { throw "App registration $ApplicationId not found in tenant $TenantId" }
    return $app.Id
}

function Ensure-FederatedCredential {
    param([string]$ApplicationId, [string]$Subject, [string]$Description)
    $oid      = Get-AppObjectId -ApplicationId $ApplicationId
    $existing = Get-AzADAppFederatedCredential -ApplicationObjectId $oid | Where-Object { $_.Subject -eq $Subject }
    if ($existing) {
        Write-Ok "FIC '$($existing.Name)' already present on $ApplicationId"
        return
    }
    if ($PSCmdlet.ShouldProcess("$ApplicationId", "Add federated credential '$IdentityName'")) {
        New-AzADAppFederatedCredential -ApplicationObjectId $oid -Name $IdentityName `
            -Issuer "https://login.microsoftonline.com/$TenantId/v2.0" `
            -Subject $Subject -Audience $Audience -Description $Description | Out-Null
        Write-Ok "FIC '$IdentityName' added to $ApplicationId ($Description)"
    }
}

# Merge new keys into existing settings without disturbing the rest.
function Set-WebAppSettings {
    param([string]$Name, [hashtable]$Settings)
    $app = Get-AzWebApp -ResourceGroupName $ResourceGroup -Name $Name
    $all = @{}
    foreach ($kv in $app.SiteConfig.AppSettings) { $all[$kv.Name] = $kv.Value }
    foreach ($k in $Settings.Keys) { $all[$k] = $Settings[$k] }
    if ($PSCmdlet.ShouldProcess($Name, "Set app settings: $($Settings.Keys -join ', ')")) {
        Set-AzWebApp -ResourceGroupName $ResourceGroup -Name $Name -AppSettings $all | Out-Null
        Write-Ok "$Name settings updated"
    }
}

function Restart-All {
    foreach ($name in $WebApps) {
        if ($PSCmdlet.ShouldProcess($name, 'Restart')) {
            Restart-AzWebApp -ResourceGroupName $ResourceGroup -Name $name | Out-Null
            Write-Ok "$name restarted"
        }
    }
}

function Set-AuthMode {
    param([ValidateSet('Federated', 'Certificate')][string]$Mode)
    foreach ($name in $WebApps) {
        Set-WebAppSettings -Name $name -Settings @{ 'Auth__Mode' = $Mode }
    }
    Restart-All
}

function Get-AuthSettings {
    param([string]$Name)
    $app = Get-AzWebApp -ResourceGroupName $ResourceGroup -Name $Name
    $out = @{}
    foreach ($kv in $app.SiteConfig.AppSettings) {
        if ($kv.Name -like 'Auth__*' -or $kv.Name -like 'Auth:*') { $out[$kv.Name] = $kv.Value }
    }
    return $out
}

# ---------------------------------------------------------------- stages
Connect-Context

switch ($Stage) {

    'Identity' {
        Write-Step "Create user-assigned identity $IdentityName in $ResourceGroup"
        $id = Get-Identity
        if ($id) { Write-Ok "Identity already exists" }
        elseif ($PSCmdlet.ShouldProcess($IdentityName, 'Create user-assigned identity')) {
            $id = New-AzUserAssignedIdentity -ResourceGroupName $ResourceGroup -Name $IdentityName -Location $Location
            Write-Ok "Created"
        }
        Write-Note "ClientId    = $($id.ClientId)      (goes into Auth__ManagedIdentityClientId)"
        Write-Note "PrincipalId = $($id.PrincipalId)   (goes into the FIC subject)"

        foreach ($name in $WebApps) {
            Write-Step "Assign identity to App Service $name"
            if ($PSCmdlet.ShouldProcess($name, "Assign $IdentityName")) {
                az webapp identity assign --resource-group $ResourceGroup --name $name --identities $id.Id --output none
                Write-Ok 'Assigned'
            }
        }
        Write-Note "$AdminAppName also hosts the MeteredTriggerJob WebJob, which inherits the identity."
    }

    'Federate' {
        $id = Get-Identity
        if (-not $id) { throw "Identity $IdentityName not found - run -Stage Identity first" }

        Write-Step "Federated credential on fulfilment app $FulfilmentAppId"
        if ($FulfilmentAppId -notmatch '^[0-9a-f]{8}-([0-9a-f]{4}-){3}[0-9a-f]{12}$') {
            throw "Set -FulfilmentAppId to the full application ID of the Marketplace Fulfillment client"
        }
        Ensure-FederatedCredential -ApplicationId $FulfilmentAppId -Subject $id.PrincipalId `
            -Description "SaaS Accelerator $WebAppNamePrefix-admin / $WebAppNamePrefix-portal - SaaS Fulfillment API"
    }

    'Settings' {
        $id = Get-Identity
        if (-not $id) { throw "Identity $IdentityName not found - run -Stage Identity first" }

        Write-Step 'Write Auth__* settings with Auth__Mode = Certificate (no behaviour change yet)'
        foreach ($name in $WebApps) {
            Set-WebAppSettings -Name $name -Settings @{
                'Auth__Mode'                    = 'Certificate'
                'Auth__ManagedIdentityClientId' = $id.ClientId
                'Auth__FulfilmentAppId'         = $FulfilmentAppId
            }
        }
        Write-Note 'Publish.ps1 the build containing AppOnlyCredentialFactory if not already live, confirm the startup log shows "Auth mode: Certificate", then run -Stage Cutover.'
    }

    'Cutover' {
        Write-Step 'Switch Auth__Mode to Federated on both apps'
        Set-AuthMode -Mode 'Federated'
        Write-Note 'Run -Stage Verify, then open a subscription in the admin site and run a plan change or activation through the portal to exercise the Fulfillment API.'
    }

    'Rollback' {
        Write-Step 'Switch Auth__Mode back to Certificate on both apps'
        Set-AuthMode -Mode 'Certificate'
        Write-Note 'SaaSApiConfiguration__ClientSecret was never removed, so this restores the previous behaviour completely.'
    }

    'Verify' {
        Write-Step 'Identity'
        $id = Get-Identity
        if ($id) { Write-Ok "$IdentityName  ClientId=$($id.ClientId)  PrincipalId=$($id.PrincipalId)" } else { Write-Note 'Identity missing' }

        Write-Step 'Identity assignment'
        foreach ($name in $WebApps) {
            $web = Get-AzWebApp -ResourceGroupName $ResourceGroup -Name $name
            $has = $null
            if ($id -and $web.Identity -and $web.Identity.UserAssignedIdentities) {
                $has = $web.Identity.UserAssignedIdentities.Keys | Where-Object { $_ -eq $id.Id }
            }
            if ($has) { Write-Ok "$name has $IdentityName" } else { Write-Note "$name does NOT have $IdentityName" }
        }

        Write-Step 'Federated credential'
        if ($id) {
            $oid = Get-AppObjectId -ApplicationId $FulfilmentAppId
            $fic = Get-AzADAppFederatedCredential -ApplicationObjectId $oid | Where-Object { $_.Subject -eq $id.PrincipalId }
            if ($fic) { Write-Ok "$FulfilmentAppId : '$($fic.Name)' issuer=$($fic.Issuer)" } else { Write-Note "$FulfilmentAppId : no FIC for $IdentityName" }
        }

        Write-Step 'Auth settings'
        foreach ($name in $WebApps) {
            Write-Host "    $name`:"
            $s = Get-AuthSettings -Name $name
            if ($s.Count -eq 0) { Write-Host '        (none)' }
            $s.GetEnumerator() | Sort-Object Name | ForEach-Object { Write-Host "        $($_.Name) = $($_.Value)" }
        }

        Write-Step 'Proof lives here'
        foreach ($name in $WebApps) {
            Write-Note "Log stream: az webapp log tail -g $ResourceGroup -n $name   -> look for 'Auth mode: Federated'"
        }
        Write-Note "Entra > Enterprise applications > rau-FulfillmentAppReg > Sign-in logs > Service principal sign-ins: credential type should read 'Federated identity credential'"
        Write-Note "Once both sites are verified, remove SaaSApiConfiguration__ClientSecret from both App Services and delete the secret on the app registration."
    }
}
