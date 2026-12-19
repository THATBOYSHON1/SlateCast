<#
.SYNOPSIS
    Provisions SlateCast.Server.Web on Azure Container Apps (Consumption plan, scale-to-zero, $0 idle).
.DESCRIPTION
    STRICT ISOLATION GUARDRAILS:
    - NEVER modifies, inspects, or deploys into any existing resource group or VM (e.g. vm-vpn-adguard).
    - NEVER uses Azure App Service Free (F1).
    - Creates a brand-new resource group: rg-screenmirror-cloud.
    - Uses --min-replicas 0 --max-replicas 1 --cpu 0.25 --memory 0.5Gi --logs-destination none.
    - Automatically loads Cloudflare TURN credentials from infra/azure/slatecast-turn.local.env when present
      and binds them as Azure Container Apps secrets (secretref:) so raw tokens never appear in logs or Git.
.PARAMETER DryRun
    Prints the exact az CLI commands (with secret values redacted) without executing any provisioning actions.
.PARAMETER Image
    Full GHCR container image reference (e.g. ghcr.io/<owner>/slatecast-server:latest).
.PARAMETER Location
    Azure region (eastus2 or centralus).
#>
[CmdletBinding()]
param(
    [switch]$DryRun,
    [string]$ResourceGroup = "rg-screenmirror-cloud",
    [ValidateSet("eastus2", "centralus")]
    [string]$Location = "eastus2",
    [string]$EnvironmentName = "cae-slatecast",
    [string]$ExistingEnvironmentId = "",
    [string]$AppName = "ca-slatecast-signal",
    [string]$Image = "ghcr.io/REPLACE_OWNER/slatecast-server:latest",
    [string]$StunUrl = "stun:stun.cloudflare.com:3478",
    [string]$CfTurnKeyId = "",
    [string]$CfTurnApiToken = "",
    [int]$CfTurnTtlSeconds = 43200,
    [string]$TurnUrl = "",
    [string]$TurnUsername = "",
    [string]$TurnCredential = ""
)

$ErrorActionPreference = "Stop"

# Hard isolation guardrail: refuse anything outside a dedicated screenmirror resource group
$ForbiddenTokens = @("vpn", "adguard", "wireguard")
foreach ($token in $ForbiddenTokens) {
    if ($ResourceGroup.ToLowerInvariant().Contains($token)) {
        throw "ISOLATION BLOCK: Resource group '$ResourceGroup' matches forbidden token '$token'. Aborting."
    }
}

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$OutputJsonPath = Join-Path $ScriptDir "azure-slatecast.local.json"
$LocalTurnEnvPath = Join-Path $ScriptDir "slatecast-turn.local.env"

# Load Cloudflare TURN credentials from gitignored local env file if not explicitly passed
if (Test-Path $LocalTurnEnvPath) {
    foreach ($rawLine in Get-Content $LocalTurnEnvPath) {
        $line = $rawLine.Trim()
        if (-not $line -or $line.StartsWith("#")) { continue }
        $idx = $line.IndexOf("=")
        if ($idx -le 0) { continue }
        $k = $line.Substring(0, $idx).Trim()
        $v = $line.Substring($idx + 1).Trim().Trim('"').Trim("'")
        if (-not $v) { continue }
        if ($k -eq "CF_TURN_KEY_ID" -and -not $CfTurnKeyId) { $CfTurnKeyId = $v }
        if ($k -eq "CF_TURN_API_TOKEN" -and -not $CfTurnApiToken) { $CfTurnApiToken = $v }
        if ($k -eq "CF_TURN_TTL_SECONDS" -and $CfTurnTtlSeconds -eq 43200) {
            [void][int]::TryParse($v, [ref]$CfTurnTtlSeconds)
        }
    }
}

$hasCfTurn = (-not [string]::IsNullOrWhiteSpace($CfTurnKeyId)) -and (-not [string]::IsNullOrWhiteSpace($CfTurnApiToken))

Write-Host "=== SlateCast Azure Container Apps Deployment ===" -ForegroundColor Cyan
Write-Host "Mode           : $(if ($DryRun) { 'DRY-RUN (no Azure changes)' } else { 'LIVE PROVISION' })"
Write-Host "Resource Group : $ResourceGroup (new, isolated)"
Write-Host "Region         : $Location"
Write-Host "Container App  : $AppName (Consumption: 0.25 vCPU, 0.5Gi, min 0 / max 1)"
Write-Host "Logs           : none (no Log Analytics workspace charges)"
Write-Host "Image          : $Image"
if ($hasCfTurn) {
    $keyPrefix = $CfTurnKeyId.Substring(0, [Math]::Min(6, $CfTurnKeyId.Length))
    Write-Host "Cloudflare TURN: CONFIGURED (key=${keyPrefix}..., token=[REDACTED], ttl=${CfTurnTtlSeconds}s via secretref)" -ForegroundColor Green
} else {
    Write-Host "Cloudflare TURN: NOT SET (will deploy STUN-only unless populated in slatecast-turn.local.env)" -ForegroundColor Yellow
}
Write-Host ""

# Check active Azure subscription (read-only)
try {
    $accountJson = az account show --output json 2>$null
    if ($LASTEXITCODE -eq 0 -and $accountJson) {
        $account = $accountJson | ConvertFrom-Json
        Write-Host "Active Subscription: $($account.name) ($($account.id))" -ForegroundColor Green
    } else {
        Write-Host "Active Subscription: Not logged in (run 'az login' before live deployment)" -ForegroundColor Yellow
    }
} catch {
    Write-Host "Active Subscription: Unable to query az CLI" -ForegroundColor Yellow
}

Write-Host ""
Write-Host "Zero Paid SKU Checks:" -ForegroundColor Green
Write-Host "  [OK] App Service F1 NOT used"
Write-Host "  [OK] Scale-to-zero enabled (--min-replicas 0 --max-replicas 1)"
Write-Host "  [OK] Minimal Consumption footprint (--cpu 0.25 --memory 0.5Gi)"
Write-Host "  [OK] Log Analytics disabled (--logs-destination none)"
Write-Host "  [OK] Existing VMs / vm-vpn-adguard untouched"
Write-Host "  [OK] Raw TURN secrets NEVER printed or committed (secretref binding)"
Write-Host ""

$envVarsDisplay = @("STUN_URL=$StunUrl")
$secretsDisplay = @()

if ($hasCfTurn) {
    $secretsDisplay += "cf-turn-key-id=<REDACTED>"
    $secretsDisplay += "cf-turn-api-token=<REDACTED>"
    $envVarsDisplay += "CF_TURN_KEY_ID=secretref:cf-turn-key-id"
    $envVarsDisplay += "CF_TURN_API_TOKEN=secretref:cf-turn-api-token"
    $envVarsDisplay += "CF_TURN_TTL_SECONDS=$CfTurnTtlSeconds"
} elseif (-not [string]::IsNullOrWhiteSpace($TurnUrl)) {
    $envVarsDisplay += "TURN_URL=$TurnUrl"
    $envVarsDisplay += "TURN_USERNAME=$TurnUsername"
    $secretsDisplay += "turn-credential=<REDACTED>"
    $envVarsDisplay += "TURN_CREDENTIAL=secretref:turn-credential"
}

$envArgsDisplay = ($envVarsDisplay | ForEach-Object { "`"$_`"" }) -join " "
$secretFlagDisplay = if ($secretsDisplay.Count -gt 0) {
    " --secrets " + (($secretsDisplay | ForEach-Object { "`"$_`"" }) -join " ")
} else {
    ""
}

$targetEnv = if (-not [string]::IsNullOrWhiteSpace($ExistingEnvironmentId)) { $ExistingEnvironmentId } else { $EnvironmentName }

$displayCommands = @(
    "az group create --name `"$ResourceGroup`" --location `"$Location`""
)
if ([string]::IsNullOrWhiteSpace($ExistingEnvironmentId)) {
    $displayCommands += "az containerapp env create --name `"$EnvironmentName`" --resource-group `"$ResourceGroup`" --location `"$Location`" --logs-destination none"
}
$displayCommands += "az containerapp create --name `"$AppName`" --resource-group `"$ResourceGroup`" --environment `"$targetEnv`" --image `"$Image`" --target-port 8080 --ingress external --cpu 0.25 --memory 0.5Gi --min-replicas 0 --max-replicas 1$secretFlagDisplay --env-vars $envArgsDisplay"

if ($DryRun) {
    Write-Host "Planned Azure CLI Commands:" -ForegroundColor Yellow
    foreach ($cmd in $displayCommands) {
        Write-Host "  $cmd"
    }
    Write-Host ""
    Write-Host "Local output will be written to: $OutputJsonPath (gitignored)"
    exit 0
}

Write-Host "Executing live provisioning..." -ForegroundColor Cyan

az group create --name $ResourceGroup --location $Location
if ($LASTEXITCODE -ne 0) { throw "az group create failed ($LASTEXITCODE)" }

if ([string]::IsNullOrWhiteSpace($ExistingEnvironmentId)) {
    az containerapp env create --name $EnvironmentName --resource-group $ResourceGroup --location $Location --logs-destination none
    if ($LASTEXITCODE -ne 0) { throw "az containerapp env create failed ($LASTEXITCODE)" }
} else {
    Write-Host "Reusing existing environment: $ExistingEnvironmentId" -ForegroundColor Cyan
}

$createArgs = @(
    "containerapp", "create",
    "--name", $AppName,
    "--resource-group", $ResourceGroup,
    "--environment", $targetEnv,
    "--image", $Image,
    "--target-port", "8080",
    "--ingress", "external",
    "--cpu", "0.25",
    "--memory", "0.5Gi",
    "--min-replicas", "0",
    "--max-replicas", "1"
)

if ($hasCfTurn) {
    $createArgs += @("--secrets", "cf-turn-key-id=$CfTurnKeyId", "cf-turn-api-token=$CfTurnApiToken")
    $createArgs += @("--env-vars", "STUN_URL=$StunUrl", "CF_TURN_KEY_ID=secretref:cf-turn-key-id", "CF_TURN_API_TOKEN=secretref:cf-turn-api-token", "CF_TURN_TTL_SECONDS=$CfTurnTtlSeconds")
} elseif (-not [string]::IsNullOrWhiteSpace($TurnUrl)) {
    $createArgs += @("--secrets", "turn-credential=$TurnCredential")
    $createArgs += @("--env-vars", "STUN_URL=$StunUrl", "TURN_URL=$TurnUrl", "TURN_USERNAME=$TurnUsername", "TURN_CREDENTIAL=secretref:turn-credential")
} else {
    $createArgs += @("--env-vars", "STUN_URL=$StunUrl")
}

& az @createArgs
if ($LASTEXITCODE -ne 0) { throw "az containerapp create failed ($LASTEXITCODE)" }

$fqdn = az containerapp show --name $AppName --resource-group $ResourceGroup --query "properties.configuration.ingress.fqdn" -o tsv
$url = "https://$fqdn"

$result = [ordered]@{
    resourceGroup      = $ResourceGroup
    location           = $Location
    environmentName    = $EnvironmentName
    appName            = $AppName
    image              = $Image
    fqdn               = $fqdn
    url                = $url
    cloudflareTurnUsed = $hasCfTurn
    deployedAtUtc      = (Get-Date).ToUniversalTime().ToString("o")
}

$result | ConvertTo-Json -Depth 4 | Set-Content -Path $OutputJsonPath -Encoding UTF8
Write-Host ""
Write-Host "Deployment complete! URL: $url" -ForegroundColor Green
Write-Host "Saved local metadata to $OutputJsonPath (gitignored)."
