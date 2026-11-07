# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License. See LICENSE file in the project root for license information.

#
# Publishes the Admin and Customer portal web apps to existing Azure App Service instances.
#

#.\Publish.ps1 `
# -WebAppNamePrefix "your-prefix" `
# -ResourceGroupForDeployment "your-resource-group"

Param(
   [string][Parameter(Mandatory)]$WebAppNamePrefix,          # Prefix used for the web applications (same as used in Deploy.ps1)
   [string][Parameter()]$ResourceGroupForDeployment,         # Name of the resource group
   [switch][Parameter()]$AdminOnly,                          # Only publish the Admin portal
   [switch][Parameter()]$CustomerOnly,                       # Only publish the Customer portal
   [switch][Parameter()]$Quiet                               # If set, only show error/warning output
)

$azCliOutput = if ($Quiet) { "none" } else { "json" }

# Pre-check: the solution targets .NET 10 (global.json rolls forward within 10.0.x).
$dotnetversion = dotnet --version
if (!$dotnetversion.StartsWith('10.')) {
    Throw "Dotnet 10 SDK not found (dotnet --version returned '$dotnetversion'). Install the .NET 10 SDK and re-run."
}

# ---------------------------------------------------------------------------
# Runtime-stack and deploy helpers.
# A runtime-stack change restarts the site AND its Kudu (SCM) endpoint. Deploying before
# Kudu is back yields "An existing connection was forcibly closed by the remote host" from
# az webapp deploy (seen 2026-11-07 on the first .NET 10 publish). So: only flip when the
# stack differs, then wait for Kudu to answer, and retry the upload a couple of times.
# ---------------------------------------------------------------------------
Function Set-DotnetRuntimeStack {
    Param([string]$ResourceGroup, [string]$SiteName, [string]$Version = "v10.0")
    $current = az webapp config show --resource-group $ResourceGroup --name $SiteName --query netFrameworkVersion --output tsv
    if ($current -eq $Version) {
        Write-Host ("   ->> {0} runtime stack already {1}" -f $SiteName, $Version)
        return $false
    }
    Write-Host ("   ->> {0} runtime stack {1} -> {2}" -f $SiteName, $current, $Version)
    az webapp config set --resource-group $ResourceGroup --name $SiteName --net-framework-version $Version --output none
    if ($LASTEXITCODE -ne 0) { Throw "Failed to set runtime stack on $SiteName." }
    return $true
}

Function Wait-ForScmSite {
    Param([string]$SiteName, [int]$TimeoutSeconds = 180)
    $scmUrl = "https://$SiteName.scm.azurewebsites.net/"
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    Write-Host ("   ->> Waiting for Kudu on {0}" -f $SiteName)
    Start-Sleep -Seconds 15
    while ((Get-Date) -lt $deadline) {
        try {
            Invoke-WebRequest -Uri $scmUrl -UseBasicParsing -TimeoutSec 20 | Out-Null
            return
        } catch {
            $resp = $_.Exception.Response
            if ($resp -ne $null -and $resp.StatusCode) { return }   # 401/403 means Kudu is answering
        }
        Start-Sleep -Seconds 10
    }
    Write-Warning "Kudu for $SiteName did not respond within $TimeoutSeconds s; attempting deploy anyway."
}

Function Invoke-ZipDeploy {
    Param([string]$ResourceGroup, [string]$SiteName, [string]$ZipPath, [string]$AzOutput = "json")
    $maxAttempts = 3
    for ($attempt = 1; $attempt -le $maxAttempts; $attempt++) {
        az webapp deploy --resource-group $ResourceGroup --name $SiteName --src-path $ZipPath --type zip --output $AzOutput
        if ($LASTEXITCODE -eq 0) { return }
        Write-Warning ("az webapp deploy to {0} failed (attempt {1} of {2})." -f $SiteName, $attempt, $maxAttempts)
        if ($attempt -lt $maxAttempts) { Wait-ForScmSite -SiteName $SiteName }
    }
    Throw "Deployment to $SiteName failed after $maxAttempts attempts."
}

# Known web-app-prefix -> resource-group mappings.
# Add more entries here as further environments are stood up.
$PrefixToResourceGroup = @{
    'rau' = 'rau-saas-commerial-marketplace-accelerator-dev'
}

if ($ResourceGroupForDeployment -eq "") {
    if ($PrefixToResourceGroup.ContainsKey($WebAppNamePrefix)) {
        $ResourceGroupForDeployment = $PrefixToResourceGroup[$WebAppNamePrefix]
    } else {
        $ResourceGroupForDeployment = $WebAppNamePrefix
    }
}

Write-Host ("   ->> Target resource group: {0}" -f $ResourceGroupForDeployment)

$WebAppNameAdmin  = $WebAppNamePrefix + "-admin"
$WebAppNamePortal = $WebAppNamePrefix + "-portal"

# Clean previous publish output
if (Test-Path '../Publish') {
    Remove-Item -Recurse -Force '../Publish'
}

if (-not $CustomerOnly) {
    Write-Host "   ->> Preparing Admin Site"
    dotnet publish ../src/AdminSite/AdminSite.csproj -c release -o ../Publish/AdminSite/ -v q

    # MeteredTriggerJob (the metered-billing WebJob) is RETIRED -- metering is now
    # emitted by the RauMetering function apps via the UsageLedger. Deliberately no
    # longer published so the IsMeteredBillingEnabled flag cannot resurrect it.
    # If the folder still exists on the web app, delete it via Kudu:
    #   site/wwwroot/app_data/jobs/triggered/MeteredTriggerJob

    Write-Host "   ->> Zipping Admin Site"
    Compress-Archive -Path ../Publish/AdminSite/* -DestinationPath ../Publish/AdminSite.zip -Force
}

if (-not $AdminOnly) {
    Write-Host "   ->> Preparing Customer Site"
    dotnet publish ../src/CustomerSite/CustomerSite.csproj -c release -o ../Publish/CustomerSite/ -v q

    Write-Host "   ->> Zipping Customer Site"
    Compress-Archive -Path ../Publish/CustomerSite/* -DestinationPath ../Publish/CustomerSite.zip -Force
}

if (-not $CustomerOnly) {
    # Stack flip first: a .NET 10 package on a v8.0 stack fails to start (500.31); v10.0 still runs the old package.
    if (Set-DotnetRuntimeStack -ResourceGroup $ResourceGroupForDeployment -SiteName $WebAppNameAdmin) { Wait-ForScmSite -SiteName $WebAppNameAdmin }
    Write-Host "   ->> Deploy Admin Portal"
    Invoke-ZipDeploy -ResourceGroup $ResourceGroupForDeployment -SiteName $WebAppNameAdmin -ZipPath "../Publish/AdminSite.zip" -AzOutput $azCliOutput
}

if (-not $AdminOnly) {
    if (Set-DotnetRuntimeStack -ResourceGroup $ResourceGroupForDeployment -SiteName $WebAppNamePortal) { Wait-ForScmSite -SiteName $WebAppNamePortal }
    Write-Host "   ->> Deploy Customer Portal"
    Invoke-ZipDeploy -ResourceGroup $ResourceGroupForDeployment -SiteName $WebAppNamePortal -ZipPath "../Publish/CustomerSite.zip" -AzOutput $azCliOutput
}

Write-Host "Publish complete."
