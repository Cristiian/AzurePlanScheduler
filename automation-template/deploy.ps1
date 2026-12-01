<#
.SYNOPSIS
    Deploys (or re-deploys, idempotently) the App Service Plan scaler to an Azure
    Automation Account: system-assigned identity, role assignments, generic
    runbook, up/down schedules, and a failure-email alert.

.DESCRIPTION
    Reusable across projects. Point -AppsConfigPath at a JSON file describing the
    apps to scale (same schema the runbook reads from the 'ScalerApps' variable).
    Re-running converges the existing deployment without breaking it.

.EXAMPLE
    ./deploy.ps1 `
        -SubscriptionId <subscription-id> `
        -ResourceGroup  my-app-rg `
        -AutomationAccountName my-automation `
        -AppsConfigPath ./apps.example.json `
        -NotifyEmail you@example.com

.NOTES
    Requires the Az PowerShell module (Az.Accounts, Az.Automation, Az.Resources,
    Az.Monitor) and an authenticated context: run Connect-AzAccount first, or pass
    -Login to have the script prompt.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $SubscriptionId,
    [Parameter(Mandatory = $true)] [string] $ResourceGroup,
    [Parameter(Mandatory = $true)] [string] $AutomationAccountName,
    [Parameter(Mandatory = $true)] [string] $AppsConfigPath,
    [Parameter(Mandatory = $true)] [string] $NotifyEmail,

    [string]   $Location   = 'eastus',
    [string]   $UpTime     = '07:00',
    [string]   $DownTime   = '21:00',
    [string]   $TimeZone   = 'America/Mexico_City',
    [string[]] $WeekDays   = @('Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday'),
    [string]   $RunbookName = 'Scale-AppServicePlan',
    [string]   $RunbookPath = "$PSScriptRoot/runbook/Scale-AppServicePlan.ps1",
    [string]   $ActionGroupName  = 'scaler-alerts',
    [string]   $ActionGroupShort = 'AzScaler',
    [switch]   $Login
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Info($m)  { Write-Host "==> $m" -ForegroundColor Cyan }
function Ok($m)    { Write-Host "    $m" -ForegroundColor Green }
function Note($m)  { Write-Host "    $m" -ForegroundColor DarkGray }

# ---------------------------------------------------------------------------
# 0. Preconditions
# ---------------------------------------------------------------------------
if (-not (Test-Path $RunbookPath)) { throw "Runbook not found: $RunbookPath" }
if (-not (Test-Path $AppsConfigPath)) { throw "Apps config not found: $AppsConfigPath" }

$appsRaw = Get-Content -Raw -Path $AppsConfigPath
$apps    = $appsRaw | ConvertFrom-Json
if (-not $apps) { throw "Apps config '$AppsConfigPath' parsed to nothing." }
# Normalize to an array (a single-object JSON parses to a scalar).
$apps = @($apps)

if ($Login) { Connect-AzAccount | Out-Null }

Info "Selecting subscription $SubscriptionId"
Set-AzContext -Subscription $SubscriptionId | Out-Null

# ---------------------------------------------------------------------------
# 1. Resource group
# ---------------------------------------------------------------------------
Info "Ensuring resource group '$ResourceGroup'"
if (-not (Get-AzResourceGroup -Name $ResourceGroup -ErrorAction SilentlyContinue)) {
    New-AzResourceGroup -Name $ResourceGroup -Location $Location | Out-Null
    Ok "Created resource group"
} else { Note "Already exists" }

# ---------------------------------------------------------------------------
# 2. Automation Account with system-assigned identity
# ---------------------------------------------------------------------------
Info "Ensuring Automation Account '$AutomationAccountName'"
$aa = Get-AzAutomationAccount -ResourceGroupName $ResourceGroup -Name $AutomationAccountName -ErrorAction SilentlyContinue
if (-not $aa) {
    $aa = New-AzAutomationAccount -ResourceGroupName $ResourceGroup -Name $AutomationAccountName `
            -Location $Location -AssignSystemIdentity
    Ok "Created Automation Account"
} else {
    Note "Already exists"
    if (-not $aa.Identity -or $aa.Identity.Type -notmatch 'SystemAssigned') {
        Info "Enabling system-assigned identity"
        Set-AzAutomationAccount -ResourceGroupName $ResourceGroup -Name $AutomationAccountName -AssignSystemIdentity | Out-Null
        $aa = Get-AzAutomationAccount -ResourceGroupName $ResourceGroup -Name $AutomationAccountName
    }
}

# Fetch the principalId from the underlying resource (reliable across Az versions),
# with a fallback to the account object itself.
$aaResource  = Get-AzResource -ResourceGroupName $ResourceGroup -Name $AutomationAccountName `
                 -ResourceType 'Microsoft.Automation/automationAccounts' -ExpandProperties -ErrorAction SilentlyContinue
$principalId = $null
if ($aaResource -and $aaResource.Identity) { $principalId = $aaResource.Identity.PrincipalId }
if (-not $principalId -and $aa.Identity) { $principalId = $aa.Identity.PrincipalId }
if (-not $principalId) {
    throw "Could not resolve the managed identity principalId. Confirm the account has a system-assigned identity."
}
Ok "Managed identity principalId: $principalId"

# ---------------------------------------------------------------------------
# 3. ScalerApps variable (drives the generic runbook)
# ---------------------------------------------------------------------------
Info "Setting Automation Variable 'ScalerApps'"
# Re-serialize so the stored value is compact, valid JSON regardless of input formatting.
$appsJson = $apps | ConvertTo-Json -Depth 8 -Compress
$existingVar = Get-AzAutomationVariable -ResourceGroupName $ResourceGroup -AutomationAccountName $AutomationAccountName `
                 -Name 'ScalerApps' -ErrorAction SilentlyContinue
if ($existingVar) {
    Set-AzAutomationVariable -ResourceGroupName $ResourceGroup -AutomationAccountName $AutomationAccountName `
        -Name 'ScalerApps' -Value $appsJson -Encrypted $false | Out-Null
    Note "Updated"
} else {
    New-AzAutomationVariable -ResourceGroupName $ResourceGroup -AutomationAccountName $AutomationAccountName `
        -Name 'ScalerApps' -Value $appsJson -Encrypted $false | Out-Null
    Ok "Created"
}

# ---------------------------------------------------------------------------
# 4. Import + publish the runbook
# ---------------------------------------------------------------------------
Info "Importing and publishing runbook '$RunbookName'"
Import-AzAutomationRunbook -ResourceGroupName $ResourceGroup -AutomationAccountName $AutomationAccountName `
    -Name $RunbookName -Type PowerShell -Path $RunbookPath -Published -Force | Out-Null
Ok "Runbook published"

# ---------------------------------------------------------------------------
# 5. Role assignments (per app; idempotent)
# ---------------------------------------------------------------------------
Info "Assigning roles to the managed identity"
function Ensure-Role($objectId, $roleName, $scope) {
    $existing = Get-AzRoleAssignment -ObjectId $objectId -RoleDefinitionName $roleName -Scope $scope -ErrorAction SilentlyContinue |
                Where-Object { $_.Scope -eq $scope }
    if ($existing) { Note "already: $roleName @ $scope"; return }
    New-AzRoleAssignment -ObjectId $objectId -RoleDefinitionName $roleName -Scope $scope | Out-Null
    Ok "assigned: $roleName @ $scope"
}

foreach ($a in $apps) {
    $planScope = "/subscriptions/$($a.SubscriptionId)/resourceGroups/$($a.ResourceGroup)/providers/Microsoft.Web/serverfarms/$($a.Plan)"
    $siteScope = "/subscriptions/$($a.SubscriptionId)/resourceGroups/$($a.ResourceGroup)/providers/Microsoft.Web/sites/$($a.Site)"
    Ensure-Role $principalId 'Web Plan Contributor' $planScope
    Ensure-Role $principalId 'Website Contributor'  $siteScope
}

# ---------------------------------------------------------------------------
# 6 + 7. Schedules and links (times are immutable -> recreate on redeploy)
# ---------------------------------------------------------------------------
function Ensure-Schedule($name, $timeHHmm, $direction) {
    $existing = Get-AzAutomationSchedule -ResourceGroupName $ResourceGroup -AutomationAccountName $AutomationAccountName `
                  -Name $name -ErrorAction SilentlyContinue
    if ($existing) {
        Remove-AzAutomationSchedule -ResourceGroupName $ResourceGroup -AutomationAccountName $AutomationAccountName `
            -Name $name -Force
    }

    # First occurrence: today at the target time, or tomorrow if that is already
    # past (Azure requires a start time at least ~5 minutes in the future).
    $parts = $timeHHmm.Split(':')
    $start = (Get-Date).Date.AddHours([int]$parts[0]).AddMinutes([int]$parts[1])
    while ($start -lt (Get-Date).AddMinutes(6)) { $start = $start.AddDays(1) }

    New-AzAutomationSchedule -ResourceGroupName $ResourceGroup -AutomationAccountName $AutomationAccountName `
        -Name $name -StartTime $start -WeekInterval 1 -DaysOfWeek $WeekDays -TimeZone $TimeZone | Out-Null

    Register-AzAutomationScheduledRunbook -ResourceGroupName $ResourceGroup -AutomationAccountName $AutomationAccountName `
        -RunbookName $RunbookName -ScheduleName $name -Parameters @{ Direction = $direction } | Out-Null
    Ok "schedule '$name' @ $timeHHmm $TimeZone -> Direction=$direction"
}

Info "Creating schedules and linking them to the runbook"
Ensure-Schedule 'weekday-up'   $UpTime   'Up'
Ensure-Schedule 'weekday-down' $DownTime 'Down'

# ---------------------------------------------------------------------------
# 8. Notification: Action Group + failure metric alert
# ---------------------------------------------------------------------------
Info "Ensuring notification (Action Group + failed-job alert)"
$emailReceiver = New-AzActionGroupReceiver -Name 'email' -EmailReceiver -EmailAddress $NotifyEmail
$ag = Set-AzActionGroup -ResourceGroupName $ResourceGroup -Name $ActionGroupName `
        -ShortName $ActionGroupShort -Receiver $emailReceiver
$agId = $ag.Id
Ok "Action Group '$ActionGroupName' -> $NotifyEmail"

$aaId = if ($aaResource -and $aaResource.ResourceId) {
    $aaResource.ResourceId
} else {
    "/subscriptions/$SubscriptionId/resourceGroups/$ResourceGroup/providers/Microsoft.Automation/automationAccounts/$AutomationAccountName"
}

$dimRunbook = New-AzMetricAlertRuleV2DimensionSelection -DimensionName 'Runbook' -ValuesToInclude $RunbookName
$dimStatus  = New-AzMetricAlertRuleV2DimensionSelection -DimensionName 'Status'  -ValuesToInclude 'Failed'
$criteria   = New-AzMetricAlertRuleV2Criteria -MetricName 'TotalJob' -MetricNamespace 'Microsoft.Automation/automationAccounts' `
                -TimeAggregation Total -Operator GreaterThanOrEqual -Threshold 1 `
                -DimensionSelection $dimRunbook, $dimStatus

Add-AzMetricAlertRuleV2 -Name "$AutomationAccountName-failed" -ResourceGroupName $ResourceGroup `
    -TargetResourceId $aaId -Condition $criteria -ActionGroupId $agId `
    -WindowSize (New-TimeSpan -Minutes 5) -Frequency (New-TimeSpan -Minutes 5) `
    -Severity 2 -Description "A '$RunbookName' job failed in $AutomationAccountName." | Out-Null
Ok "Alert '$AutomationAccountName-failed' on failed jobs -> Action Group"

# ---------------------------------------------------------------------------
# 9. Summary
# ---------------------------------------------------------------------------
Write-Host ""
Info "Done. Summary:"
Note "Automation Account : $AutomationAccountName ($ResourceGroup / $SubscriptionId)"
Note "Managed identity   : $principalId"
Note "Runbook            : $RunbookName (published)"
Note "Apps managed       : $(( $apps | ForEach-Object { $_.Site } ) -join ', ')"
Note "Schedules          : weekday-up @ $UpTime, weekday-down @ $DownTime ($TimeZone), $($WeekDays -join '/')"
Note "Notifications       : $NotifyEmail on Failed job"
Write-Host ""
Note "Next: test the runbook -> Start with Direction=Down then Direction=Up, and"
Note "verify from the Action Group blade with 'Test action group' (check spam once)."
