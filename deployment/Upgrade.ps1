# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License. See LICENSE file in the project root for license information.

#
# Powershell script to deploy the resources - Customer portal, Publisher portal and the Azure SQL Database
#

Param(
   [string][Parameter(Mandatory)]$WebAppNamePrefix, # Prefix used for creating web applications
   [string][Parameter(Mandatory)]$ResourceGroupForDeployment # Name of the resource group to deploy the resources
)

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

# Define the message
$message = @"
The SaaS Accelerator is offered under the MIT License as open source software and is not supported by Microsoft.

If you need help with the accelerator or would like to report defects or feature requests use the Issues feature on the GitHub repository at https://aka.ms/SaaSAccelerator

Do you agree? (Y/N)
"@

# Display the message in yellow
Write-Host $message -ForegroundColor Yellow

# Prompt the user for input
$response = Read-Host


# Check the user's response
if ($response -ne 'Y' -and $response -ne 'y') {
    Write-Host "You did not agree. Exiting..." -ForegroundColor Red
    exit
}

# Proceed if the user agrees
Write-Host "Thank you for agreeing. Proceeding with the script..." -ForegroundColor Green


#Get TenantID if not set as argument
	$currentContext = az account show | ConvertFrom-Json
	$currentTenant = $currentContext.tenantId
	$currentSubscription = $currentContext.id

	Get-AzTenant | Format-Table
	$TenantID = $null
    if (!($TenantID = Read-Host "⌨  Type your TenantID or press Enter to accept your current one [$currentTenant]")) { $TenantID = $currentTenant }

	#Get Azure Subscription if not set as argument
	Get-AzSubscription -TenantId $TenantID | Format-Table
	$AzureSubscriptionID = $null
	if (!($AzureSubscriptionID = Read-Host "⌨  Type your SubscriptionID or press Enter to accept your current one [$currentSubscription]")) { $AzureSubscriptionID = $currentSubscription }
	#Set the AZ Cli context

	az account set -s $AzureSubscriptionID
	Write-Host "🔑 Azure Subscription '$AzureSubscriptionID' selected."

#endregion

Function String-Between
{
	[CmdletBinding()]
	Param(
		[Parameter(Mandatory=$true)][String]$Source,
		[Parameter(Mandatory=$true)][String]$Start,
		[Parameter(Mandatory=$true)][String]$End
	)
	$sIndex = $Source.indexOf($Start) + $Start.length
	$eIndex = $Source.indexOf($End, $sIndex)
	return $Source.Substring($sIndex, $eIndex-$sIndex)
}

# Setting variables
$ErrorActionPreference = "Stop"
$WebAppNameAdmin=$WebAppNamePrefix+"-admin"
$WebAppNamePortal=$WebAppNamePrefix+"-portal"
$KeyVault=$WebAppNamePrefix+"-kv"
$SQLDatabaseName = $WebAppNamePrefix +"AMPSaaSDB"
$SQLServerName = $WebAppNamePrefix + "-sql"
$ServerUri = $SQLServerName+".database.windows.net"
$ServerUriPrivate = $SQLServerName+".privatelink.database.windows.net"

#region Ensure Web App managed identities have Key Vault access
Write-Host "🔎 Resolving Web App managed identities"
$WebAppNameAdminId  = az webapp identity show -g $ResourceGroupForDeployment -n $WebAppNameAdmin  --query principalId -o tsv
$WebAppNamePortalId = az webapp identity show -g $ResourceGroupForDeployment -n $WebAppNamePortal --query principalId -o tsv

Write-Host "🔎 Inspecting Key Vault authorization mode"
$kv = az keyvault show -n $KeyVault -g $ResourceGroupForDeployment | ConvertFrom-Json
$kvScope = $kv.id
$secretsReaderRole = 'Key Vault Secrets User'

if ($kv.properties.enableRbacAuthorization -eq $true) {
    Write-Host "➡️ KV is RBAC-enabled — assigning RBAC roles"
    $existingAdmin  = az role assignment list --assignee $WebAppNameAdminId  --scope $kvScope --role $secretsReaderRole | ConvertFrom-Json
    $existingPortal = az role assignment list --assignee $WebAppNamePortalId --scope $kvScope --role $secretsReaderRole | ConvertFrom-Json
    if (-not $existingAdmin)  { az role assignment create --role $secretsReaderRole --assignee $WebAppNameAdminId  --scope $kvScope | Out-Null }
    if (-not $existingPortal) { az role assignment create --role $secretsReaderRole --assignee $WebAppNamePortalId --scope $kvScope | Out-Null }
} else {
    Write-Host "➡️ KV uses access policies — setting policies"
    az keyvault set-policy --name $KeyVault --object-id $WebAppNameAdminId  --secret-permissions get list --key-permissions get list | Out-Null
    az keyvault set-policy --name $KeyVault --object-id $WebAppNamePortalId --secret-permissions get list --key-permissions get list | Out-Null
}
#endregion

#region Deploy Database

# Ask user if their env is private end point protected and run a if else based on the response
$isPEenv = Read-Host "Is your environment setup with private endpoints? (Y/N)"

#### THIS SECTION DEPLOYS CODE AND DATABASE CHANGES
Write-host "#### STEP 1 Database deployment start####"

if ($isPEenv -ne 'Y' -and $isPEenv -ne 'y') {

	Write-host "## STEP 1.1 Retrieved ConnectionString from KeyVault"
	$ConnectionString = az keyvault secret show `
		--vault-name $KeyVault `
		--name "DefaultConnection" `
		--query "{value:value}" `
		--output tsv

	# Build a local-only variant of the connection string for Invoke-Sqlcmd.
	# Strips any Authentication=... keyword (we will pass an AAD access token
	# from the current az CLI session via -AccessToken) and ensures the cert
	# check is relaxed so Invoke-Sqlcmd does not reject the Azure SQL cert.
	$LocalCnx = $ConnectionString -replace '(?i)(^|;)\s*Authentication\s*=[^;]*;?', '$1'
	if ($LocalCnx -notmatch '(?i)TrustServerCertificate\s*=') {
		if (-not $LocalCnx.TrimEnd().EndsWith(';')) { $LocalCnx += ';' }
		$LocalCnx += 'TrustServerCertificate=True;'
	}

	Write-host "## STEP 1.1a Acquiring AAD access token for Azure SQL from the current az CLI session"
	$SqlAccessToken = az account get-access-token --resource https://database.windows.net/ --query accessToken -o tsv
	if ([string]::IsNullOrWhiteSpace($SqlAccessToken)) {
		throw "Could not obtain an Azure SQL access token. Run 'az login' and retry."
	}

	Write-host "## STEP 1.2 Update connection string to the Adminsite project"
	Set-Content -Path ../src/AdminSite/appsettings.Development.json -value "{`"ConnectionStrings`": {`"DefaultConnection`":`"$ConnectionString`"}}"

	Write-host "## STEP 1.3 START Generating migration script"
	dotnet tool restore
	dotnet ef migrations script `
		--idempotent `
		--context SaaSKitContext `
		--project ../src/DataAccess/DataAccess.csproj `
		--startup-project ../src/AdminSite/AdminSite.csproj `
		--output script.sql

	Write-Host "## STEP 1.3a Normalizing UK date literals (dd/MM/yyyy -> ISO-8601)"
	$scriptPath = Join-Path $PWD 'script.sql'
	$raw = Get-Content -Path $scriptPath -Raw
	$pattern = [regex]"'(?<d>\d{1,2})/(?<m>\d{1,2})/(?<y>\d{2,4})(?: (?<H>\d{1,2}):(?<N>\d{2}):(?<S>\d{2}))?'"
	$norm = $pattern.Replace($raw, {
		param($m)
		$d  = [int]$m.Groups['d'].Value
		$mo = [int]$m.Groups['m'].Value
		$y  = [int]$m.Groups['y'].Value
		if ($y -lt 100) { $y += 2000 }
		$H = if ($m.Groups['H'].Success) { [int]$m.Groups['H'].Value } else { 0 }
		$N = if ($m.Groups['N'].Success) { [int]$m.Groups['N'].Value } else { 0 }
		$S = if ($m.Groups['S'].Success) { [int]$m.Groups['S'].Value } else { 0 }
		try {
			$dt = [datetime]::new($y, $mo, $d, $H, $N, $S)
			if ($m.Groups['H'].Success) { return "'{0:yyyy-MM-ddTHH:mm:ss}'" -f $dt } else { return "'{0:yyyy-MM-dd}'" -f $dt }
		} catch { return $m.Value }
	})
	$norm = "SET NOCOUNT ON;`r`nSET DATEFORMAT dmy;`r`n" + $norm
	Set-Content -Path $scriptPath -Value $norm -Encoding UTF8

    $compatibilityScript = "
	IF OBJECT_ID(N'[__EFMigrationsHistory]') IS NULL
	-- No __EFMigrations table means Database has not been upgraded to support EF Migrations
	BEGIN
		CREATE TABLE [__EFMigrationsHistory] (
			[MigrationId] nvarchar(150) NOT NULL,
			[ProductVersion] nvarchar(32) NOT NULL,
			CONSTRAINT [PK___EFMigrationsHistory] PRIMARY KEY ([MigrationId])
		);

		IF (SELECT TOP 1 VersionNumber FROM DatabaseVersionHistory ORDER BY CreateBy DESC) = '2.10'
			INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
				VALUES (N'20221118045814_Baseline_v2', N'6.0.1');

		IF (SELECT TOP 1 VersionNumber FROM DatabaseVersionHistory ORDER BY CreateBy DESC) = '5.00'
			INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
				VALUES (N'20221118045814_Baseline_v2', N'6.0.1'), (N'20221118203340_Baseline_v5', N'6.0.1');

		IF (SELECT TOP 1 VersionNumber FROM DatabaseVersionHistory ORDER BY CreateBy DESC) = '6.10'
			INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
				VALUES (N'20221118045814_Baseline_v2', N'6.0.1'), (N'20221118203340_Baseline_v5', N'6.0.1'), (N'20221118211554_Baseline_v6', N'6.0.1');
	END;
	GO"


	Write-host "## STEP 1.4 Running compatibility script"
	Invoke-Sqlcmd -query $compatibilityScript -ConnectionString $LocalCnx -AccessToken $SqlAccessToken


	Write-host "## STEP 1.5 START: Run migration against database"
	Invoke-Sqlcmd -inputFile script.sql -ConnectionString $LocalCnx -AccessToken $SqlAccessToken

} else
{
	Write-host "## STEP 1.1 Constructing connection string with AAD auth"
	$ConnectionString="Server=tcp:"+$ServerUriPrivate+";Database="+$SQLDatabaseName+";TrustServerCertificate=True;Authentication=Active Directory Default;"

	Write-host "## STEP 1.2 Update connection string to the Adminsite project"
	Set-Content -Path ../src/AdminSite/appsettings.Development.json -value "{`"ConnectionStrings`": {`"DefaultConnection`":`"$ConnectionString`"}}"

	Write-host "## STEP 1.3 START Generating migration script"
	dotnet tool restore
	dotnet ef migrations script `
		--idempotent `
		--context SaaSKitContext `
		--project ../src/DataAccess/DataAccess.csproj `
		--startup-project ../src/AdminSite/AdminSite.csproj `
		--output script.sql

	Write-Host "## STEP 1.3a Normalizing UK date literals (dd/MM/yyyy -> ISO-8601)"
	$scriptPath = Join-Path $PWD 'script.sql'
	$raw = Get-Content -Path $scriptPath -Raw
	$pattern = [regex]"'(?<d>\d{1,2})/(?<m>\d{1,2})/(?<y>\d{2,4})(?: (?<H>\d{1,2}):(?<N>\d{2}):(?<S>\d{2}))?'"
	$norm = $pattern.Replace($raw, {
		param($m)
		$d  = [int]$m.Groups['d'].Value
		$mo = [int]$m.Groups['m'].Value
		$y  = [int]$m.Groups['y'].Value
		if ($y -lt 100) { $y += 2000 }
		$H = if ($m.Groups['H'].Success) { [int]$m.Groups['H'].Value } else { 0 }
		$N = if ($m.Groups['N'].Success) { [int]$m.Groups['N'].Value } else { 0 }
		$S = if ($m.Groups['S'].Success) { [int]$m.Groups['S'].Value } else { 0 }
		try {
			$dt = [datetime]::new($y, $mo, $d, $H, $N, $S)
			if ($m.Groups['H'].Success) { return "'{0:yyyy-MM-ddTHH:mm:ss}'" -f $dt } else { return "'{0:yyyy-MM-dd}'" -f $dt }
		} catch { return $m.Value }
	})
	$norm = "SET NOCOUNT ON;`r`nSET DATEFORMAT dmy;`r`n" + $norm
	Set-Content -Path $scriptPath -Value $norm -Encoding UTF8

	Write-Host "## STEP 1.4 Getting the IP"
	$currentIP = (Invoke-WebRequest -Uri "http://ifconfig.me/ip").Content.Trim()

	Write-Host "## STEP 1.5 Add the current IP to the SQL server firewall rules"
	az sql server firewall-rule create `
		--resource-group $ResourceGroupForDeployment `
		--server $SQLServerName `
		--name "SAAllowCurrentIP" `
		--start-ip-address $currentIP `
		--end-ip-address $currentIP

	Write-Host "## STEP 1.6 Current IP added to SQL server firewall rules." -ForegroundColor Green

	Write-host "## STEP 1.7 ➡️ Execute SQL schema/data script"
	Invoke-Sqlcmd -InputFile ./script.sql -ConnectionString $ConnectionString

	Write-host "## STEP 1.8 START: Removing the client IP which was added at 1.5"
	az sql server firewall-rule delete `
		--resource-group $ResourceGroupForDeployment `
		--server $SQLServerName `
		--name "SAAllowCurrentIP" `
}

Remove-Item -Path ../src/AdminSite/appsettings.Development.json
Remove-Item -Path script.sql

Write-host "#### Database Deployment complete ####"


#endregion Deploy Database

#region Deploy code

Write-host "#### STEP 2 Deploying new code ####"

Write-host "## STEP 2.1 Building Admin Portal"
dotnet publish ../src/AdminSite/AdminSite.csproj -v q -c release -o ../Publish/AdminSite/

# STEP 2.2 removed: MeteredTriggerJob (the metered-billing WebJob) is RETIRED --
# metering is emitted by the RauMetering function apps via the UsageLedger.
# Deliberately not published so the IsMeteredBillingEnabled flag cannot resurrect it.

Write-host "## STEP 2.3 Building Customer Portal"
dotnet publish ../src/CustomerSite/CustomerSite.csproj -v q -c release -o ../Publish/CustomerSite

Write-host "## STEP 2.4 Compress packages."
Compress-Archive -Path ../Publish/CustomerSite/* -DestinationPath ../Publish/CustomerSite.zip -Force
Compress-Archive -Path ../Publish/AdminSite/* -DestinationPath ../Publish/AdminSite.zip -Force

Write-host "## STEP 2.0 Ensuring App Service runtime stack is .NET 10 (must precede the zip deploy)"
if (Set-DotnetRuntimeStack -ResourceGroup $ResourceGroupForDeployment -SiteName $WebAppNameAdmin)  { Wait-ForScmSite -SiteName $WebAppNameAdmin }
if (Set-DotnetRuntimeStack -ResourceGroup $ResourceGroupForDeployment -SiteName $WebAppNamePortal) { Wait-ForScmSite -SiteName $WebAppNamePortal }

Write-host "## STEP 2.5 Deploying code to Admin Portal"
Invoke-ZipDeploy -ResourceGroup $ResourceGroupForDeployment -SiteName $WebAppNameAdmin -ZipPath "../Publish/AdminSite.zip"
Write-host "## Deployed code to Admin Portal"

Write-host "## STEP 2.6 Deploying code to Customer Portal"
Invoke-ZipDeploy -ResourceGroup $ResourceGroupForDeployment -SiteName $WebAppNamePortal -ZipPath "../Publish/CustomerSite.zip"
Write-host "## Deployed code to Customer Portal"

#endregion Deploy code

Remove-Item -Path ../Publish -recurse -Force
Write-host "#### Code deployment complete ####"
Write-host ""
Write-host "#### The upgrade process has completed successfully ####"
Write-host ""
Write-host "#### Warning!!! ####"
Write-host "#### If the upgrade is to >=7.5.0, MeterScheduler feature is pre-enabled and changed to DB config instead of the App Service configuration. Please update the IsMeteredBillingEnabled value accordingly in the Admin portal -> Settings page. ####"
Write-host "#### "
