<#
.SYNOPSIS
    Read-only report of the live Azure setup behind the App Service scaler.

.DESCRIPTION
    Every call only reads. Nothing is created, changed or deleted, and the active
    CLI subscription is not switched: each query names the subscription.

    Sign in once per tenant before running (keeps your other sign-ins):
        az login --tenant <tenant-id>
    To restore a previous default subscription afterwards:
        az account set --subscription <id>

    Requires the Azure CLI. Works on Windows PowerShell 5.1.

    Values not passed as parameters are read from verify.local.psd1 next to this
    script (not committed). Start from verify.local.example.psd1.

.EXAMPLE
    .\verify.ps1

.EXAMPLE
    .\verify.ps1 -SubscriptionId <id> -ResourceGroup <rg> -AutomationAccountName <name> -SqlServer '' -RouterAppId ''
#>
[CmdletBinding()]
param(
    [string] $SubscriptionId        = '',
    [string] $ResourceGroup         = '',
    [string] $AutomationAccountName = '',
    [string] $RunbookName           = 'Scale-AppServicePlan',
    # Empty SqlServer or Database skips the database check.
    [string] $SqlServer             = '',
    [string] $Database              = '',
    # App registration whose secret dates are shown. Empty string skips the check.
    [string] $RouterAppId           = '',
    [int]    $HistoryDays           = 10,
    [switch] $ShowRunbook,
    [switch] $CheckDevOps
)

# $PSScriptRoot is empty in parameter defaults under PS 5.1 -File, so load here.
$localFile = Join-Path $PSScriptRoot 'verify.local.psd1'
if (Test-Path $localFile) {
    $local = Import-PowerShellDataFile $localFile
    foreach ($key in $local.Keys) {
        if (-not $PSBoundParameters.ContainsKey($key)) { Set-Variable -Name $key -Value $local[$key] }
    }
}
foreach ($required in 'SubscriptionId', 'ResourceGroup', 'AutomationAccountName') {
    if (-not (Get-Variable -Name $required -ValueOnly)) {
        throw "Missing -$required. Pass it, or copy verify.local.example.psd1 to verify.local.psd1."
    }
}

function Section($title) { Write-Host ""; Write-Host "=== $title" -ForegroundColor Cyan }

# GET an ARM URL. Keep URLs to a single query parameter: az is a .cmd file on
# Windows and an '&' in an argument is read as a command separator.
function Get-Arm($path) {
    $json = az rest --method get --url "https://management.azure.com$path" -o json
    if ($LASTEXITCODE -ne 0) { Write-Warning "Could not read $path"; return $null }
    return ($json | Out-String | ConvertFrom-Json)
}

if (-not (Get-Command az -ErrorAction SilentlyContinue)) { throw 'Azure CLI (az) is not installed.' }

$account = az account show --subscription $SubscriptionId -o json | Out-String
if ($LASTEXITCODE -ne 0) {
    throw "No sign-in for subscription $SubscriptionId. Run: az login --tenant <tenant-id>"
}
$account = $account | ConvertFrom-Json

$rgPath = "/subscriptions/$SubscriptionId/resourceGroups/$ResourceGroup"
$aaPath = "$rgPath/providers/Microsoft.Automation/automationAccounts/$AutomationAccountName"

Section "Context"
"local time   : $(Get-Date -Format 'ddd yyyy-MM-dd HH:mm zzz')"
"subscription : $SubscriptionId"
"tenant       : $($account.tenantId)"

Section "Resources"
az resource list --subscription $SubscriptionId --query "[].{rg:resourceGroup,type:type,name:name,sku:sku.name,location:location}" -o table

Section "App Service plans"
az appservice plan list --subscription $SubscriptionId --query "[].{name:name,rg:resourceGroup,sku:sku.name,tier:sku.tier,apps:numberOfSites}" -o table

Section "Web apps (state and Always On)"
$apps = az webapp list --subscription $SubscriptionId --query "[].{name:name,rg:resourceGroup,plan:appServicePlanId,state:state}" -o json | Out-String | ConvertFrom-Json
foreach ($app in $apps) {
    $alwaysOn = az webapp config show --subscription $SubscriptionId -g $app.rg -n $app.name --query alwaysOn -o tsv
    "$($app.name) rg=$($app.rg) plan=$(($app.plan -split '/')[-1]) state=$($app.state) alwaysOn=$alwaysOn"
}

Section "Role assignments"
az role assignment list --subscription $SubscriptionId --all --query "[].{principalId:principalId,type:principalType,role:roleDefinitionName,scope:scope}" -o table

Section "Automation account"
$aa = Get-Arm "$($aaPath)?api-version=2023-11-01"
if ($aa) { "identity=$($aa.identity.type) principalId=$($aa.identity.principalId)" }

Section "Runbooks"
$runbooks = Get-Arm "$aaPath/runbooks?api-version=2023-11-01"
foreach ($r in $runbooks.value) {
    "$($r.name) state=$($r.properties.state) type=$($r.properties.runbookType) modified=$($r.properties.lastModifiedTime)"
}

Section "Schedules"
$schedules = Get-Arm "$aaPath/schedules?api-version=2023-11-01"
foreach ($s in $schedules.value) {
    $p = $s.properties
    "$($s.name) enabled=$($p.isEnabled) $($p.frequency)/$($p.interval) days=$($p.advancedSchedule.weekDays -join ',') tz=$($p.timeZone) next=$($p.nextRun)"
}

Section "Schedule links"
$links = Get-Arm "$aaPath/jobSchedules?api-version=2023-11-01"
foreach ($l in $links.value) {
    $d = Get-Arm "$aaPath/jobSchedules/$($l.properties.jobScheduleId)?api-version=2023-11-01"
    "$($d.properties.schedule.name) -> $($d.properties.runbook.name) $($d.properties.parameters | ConvertTo-Json -Compress)"
}

Section "Recent jobs (newest first, UTC)"
$jobs = Get-Arm "$aaPath/jobs?api-version=2023-11-01"
$jobs.value | Sort-Object { $_.properties.creationTime } -Descending | Select-Object -First 14 | ForEach-Object {
    "$($_.properties.creationTime) $($_.properties.runbook.name) $($_.properties.status)"
}

Section "Automation variables and source control (names)"
$vars = Get-Arm "$aaPath/variables?api-version=2023-11-01"
"variables      : $(($vars.value.name) -join ', ')"
$sources = Get-Arm "$aaPath/sourceControls?api-version=2023-11-01"
"source control : $(($sources.value | ForEach-Object { "$($_.name) $($_.properties.repoUrl) $($_.properties.branch)" }) -join '; ')"

if ($ShowRunbook) {
    Section "Published runbook content"
    az rest --method get --url "https://management.azure.com$aaPath/runbooks/$RunbookName/content?api-version=2023-11-01"
}

Section "Action groups"
$groups = Get-Arm "$rgPath/providers/Microsoft.Insights/actionGroups?api-version=2023-01-01"
foreach ($g in $groups.value) {
    "$($g.name) enabled=$($g.properties.enabled) emails=$($g.properties.emailReceivers.emailAddress -join ',')"
}

Section "Metric alerts"
$alerts = Get-Arm "$rgPath/providers/Microsoft.Insights/metricAlerts?api-version=2018-03-01"
foreach ($m in $alerts.value) {
    $p = $m.properties
    $actions = ($p.actions.actionGroupId | ForEach-Object { ($_ -split '/')[-1] }) -join ','
    "$($m.name) enabled=$($p.enabled) window=$($p.windowSize) every=$($p.evaluationFrequency) actions=$actions"
    foreach ($c in $p.criteria.allOf) {
        "  $($c.metricName) $($c.operator) $($c.threshold)"
        foreach ($dim in $c.dimensions) { "  $($dim.name) $($dim.operator) $($dim.values -join ',')" }
    }
}

if ($SqlServer -and $Database) {
    Section "SQL database"
    $db = Get-Arm "$rgPath/providers/Microsoft.Sql/servers/$SqlServer/databases/$($Database)?api-version=2021-11-01"
    if ($db) {
        "$($db.name) sku=$($db.sku.name)/$($db.sku.tier) capacity=$($db.sku.capacity) maxBytes=$($db.properties.maxSizeBytes) status=$($db.properties.status)"
    }
}

Section "Successful plan and site config writes, last $HistoryDays days (who changed them)"
$events = az monitor activity-log list --subscription $SubscriptionId --resource-group $ResourceGroup --offset "$($HistoryDays)d" --max-events 1000 --query "[?status.value=='Succeeded' && (operationName.value=='Microsoft.Web/serverfarms/write' || operationName.value=='Microsoft.Web/sites/config/write')].{time:eventTimestamp,op:operationName.value,caller:caller}" -o json | Out-String | ConvertFrom-Json
$events | ForEach-Object { $_ } | Sort-Object time -Descending | ForEach-Object { "$($_.time) $($_.op) caller=$($_.caller)" }

# 'az ad' and Azure DevOps use the ACTIVE account, not --subscription.
$activeTenant = az account show --query tenantId -o tsv

if ($RouterAppId) {
    Section "Router app registration: secret dates (values are never shown)"
    if ($activeTenant -eq $account.tenantId) {
        az ad app credential list --id $RouterAppId --query "[].{name:displayName,start:startDateTime,end:endDateTime}" -o table
    } else {
        Write-Warning "Skipped: the active account is in another tenant. Run: az account set --subscription $SubscriptionId"
    }
}

if ($CheckDevOps) {
    Section "Azure DevOps organizations visible to the active account"
    $ado = '499b84ac-1321-427f-aa17-267ca6975798'   # public resource id of Azure DevOps
    $me = az rest --method get --resource $ado --url "https://app.vssps.visualstudio.com/_apis/profile/profiles/me?api-version=7.1" -o json | Out-String
    if ($LASTEXITCODE -eq 0) {
        $id = ($me | ConvertFrom-Json).id
        az rest --method get --resource $ado --url "https://app.vssps.visualstudio.com/_apis/accounts?memberId=$id" -o json
    } else {
        Write-Warning "No Azure DevOps profile reachable with the active account."
    }
}
