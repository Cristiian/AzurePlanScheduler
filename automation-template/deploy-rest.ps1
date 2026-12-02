<#
.SYNOPSIS
    Deploys the App Service scaler using only the Azure CLI (REST calls). No Az
    PowerShell module needed. Works on Windows PowerShell 5.1.

.DESCRIPTION
    PREVIEW BY DEFAULT: without -Apply it only reads and reports what it would do.
    The active CLI subscription is never switched; every call names it.
    Existing role assignments, schedules and schedule links are left as they are.
    The runbook, the 'ScalerApps' variable, the action group and the alert are
    written again on each -Apply.

    The format of the file at -AppsConfigPath picks the version:
    - A list of apps (see apps.example.json) deploys version 1: runbook
      'Scale-AppServicePlan' on PowerShell 7.2 and schedules with a Direction.
    - An object with "Version": 2 (see apps.v2.example.json) deploys version 2:
      runbook 'Scale-Resources' on a PowerShell 7.6 runtime environment, the
      'ScalerApps' variable, the 'ScalerState' variable (created empty, never
      overwritten) and, with -WithSchedules, '<schedule>-up' and '<schedule>-down'
      for every schedule named in the file. It stops if one of those schedules is
      already linked to another runbook, since two schedulers must never act on the
      same plan.

.EXAMPLE
    # Preview
    .\deploy-rest.ps1 -SubscriptionId <id> -ResourceGroup <rg> -AutomationAccountName <name> `
        -AppsConfigPath .\apps.<name>.local.json -NotifyEmail <address>

.EXAMPLE
    # Create everything except the schedules, to test by hand first
    .\deploy-rest.ps1 ... -Apply

.EXAMPLE
    # Add the schedules once the manual test works
    .\deploy-rest.ps1 ... -Apply -WithSchedules
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $SubscriptionId,
    [Parameter(Mandatory = $true)] [string] $ResourceGroup,
    [Parameter(Mandatory = $true)] [string] $AutomationAccountName,
    [Parameter(Mandatory = $true)] [string] $AppsConfigPath,
    [Parameter(Mandatory = $true)] [string] $NotifyEmail,

    [string] $Location   = 'eastus',
    [string] $UpTime     = '07:00',
    [string] $DownTime   = '21:00',
    [string] $TimeZone   = 'America/Mexico_City',
    # Offset of $TimeZone, used only to compute the first start time.
    [string] $UtcOffset  = '-06:00',
    [string[]] $WeekDays = @('Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday'),
    [ValidateSet('All', 'Failed')] [string] $NotifyOn = 'All',
    [string] $RunbookName = '',   # default: Scale-AppServicePlan (version 1) or Scale-Resources (version 2)
    [string] $RunbookPath = '',   # default: .\runbook\ next to this script
    [string] $RuntimeEnvironmentName = 'PowerShell-7.6',   # version 2 only
    [string] $RuntimeVersion = '7.6',
    [string] $AzVersion = '15.1.0',
    [string] $ActionGroupName = 'scaler-alerts',
    [switch] $WithSchedules,
    [switch] $Apply
)

$ErrorActionPreference = 'Stop'

function Step($m) { Write-Host ""; Write-Host "==> $m" -ForegroundColor Cyan }
function Say($m)  { Write-Host "    $m" }

# Runs az and stops on failure. stderr is left alone (redirecting it breaks PS 5.1).
function Invoke-Az {
    $previous = $ErrorActionPreference
    $script:ErrorActionPreference = 'Continue'
    $out = & az @args
    $code = $LASTEXITCODE
    $script:ErrorActionPreference = $previous
    if ($code -ne 0) { throw "az failed (exit $code): $($args -join ' ')" }
    return ($out | Out-String)
}

# Single query parameter per URL: az is a .cmd file, so '&' would split the command.
# Every call names the subscription, so the CLI default is never used.
function Get-Arm($path, $sub = $SubscriptionId) {
    return (Invoke-Az rest --method get --subscription $sub --url "https://management.azure.com$path" -o json | ConvertFrom-Json)
}

# Like Get-Arm, but a missing resource gives $null.
function Find-Arm($path) {
    try { return Get-Arm $path } catch { return $null }
}

function Send-Arm($method, $path, $body) {
    if (-not $Apply) { Say "would $($method.ToUpper()) $path"; return }
    $a = @('rest', '--method', $method, '--subscription', $SubscriptionId, '--url', "https://management.azure.com$path", '-o', 'none')
    $file = $null
    if ($null -ne $body) {
        $file = [IO.Path]::GetTempFileName()
        [IO.File]::WriteAllText($file, ($body | ConvertTo-Json -Depth 20))
        $a += @('--body', "@$file")
    }
    try { Invoke-Az @a | Out-Null } finally { if ($file) { Remove-Item $file -Force } }
    Say "done: $($method.ToUpper()) $path"
}

# --- Inputs -----------------------------------------------------------------
# Windows PowerShell 5.1 leaves $PSScriptRoot empty in parameter defaults under -File.
if (-not (Test-Path $AppsConfigPath)) { throw "Apps config not found: $AppsConfigPath" }
$parsed = Get-Content -Raw $AppsConfigPath | ConvertFrom-Json
$v2 = $null -ne $parsed.Version
if ($v2 -and $parsed.Version -ne 2) { throw "Apps config is version $($parsed.Version); this script knows versions 1 (a list) and 2." }
if (-not $RunbookName) { $RunbookName = if ($v2) { 'Scale-Resources' } else { 'Scale-AppServicePlan' } }
if (-not $RunbookPath) { $RunbookPath = Join-Path $PSScriptRoot "runbook\$RunbookName.ps1" }
if (-not (Test-Path $RunbookPath)) { throw "Runbook not found: $RunbookPath" }

# What to manage, whatever the version: plans with the sites on them.
if ($v2) {
    # The runbook's own checks, so the file is judged exactly as the runbook will.
    $ast = [System.Management.Automation.Language.Parser]::ParseFile((Resolve-Path $RunbookPath).Path, [ref]$null, [ref]$null)
    $KnownTypes = @('AppServicePlan'); $OtherTiers = @('Skip', 'RestoreLater', 'Apply')
    foreach ($f in $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $false)) {
        if ($f.Name -in 'Test-ScalerConfig', 'Test-SameSku', 'Get-ResourceKey') { . ([scriptblock]::Create($f.Extent.Text)) }
    }
    $problems = @(Test-ScalerConfig $parsed)
    if ($problems.Count -gt 0) { throw ("The apps file is not usable:`n" + ($problems -join "`n")) }
    $plans = @($parsed.Resources | Where-Object { $_.Type -eq 'AppServicePlan' } | ForEach-Object {
        @{ SubscriptionId = $_.SubscriptionId; ResourceGroup = $_.ResourceGroup; Plan = $_.Plan; Sites = @($_.Sites | ForEach-Object { $_.Name }) } })
    $scheduleNames = @($parsed.Resources | ForEach-Object { $_.Schedule } | Select-Object -Unique)
    $appsJson = ConvertTo-Json -InputObject $parsed -Depth 8 -Compress
}
else {
    $apps = @($parsed | ForEach-Object { $_ })
    $plans = @($apps | ForEach-Object { @{ SubscriptionId = $_.SubscriptionId; ResourceGroup = $_.ResourceGroup; Plan = $_.Plan; Sites = @($_.Site) } })
    $scheduleNames = @('weekday')
    $appsJson = ConvertTo-Json -InputObject $apps -Depth 8 -Compress
}

$rg     = "/subscriptions/$SubscriptionId/resourceGroups/$ResourceGroup"
$aaId   = "$rg/providers/Microsoft.Automation/automationAccounts/$AutomationAccountName"
$aaApi  = if ($v2) { 'api-version=2024-10-23' } else { 'api-version=2023-11-01' }

if (-not $Apply) { Write-Host "PREVIEW: nothing will be changed. Add -Apply to deploy." -ForegroundColor Yellow }
Say "Version $(if ($v2) { 2 } else { 1 }) of the apps file: runbook '$RunbookName'"

Step "Checking the apps to manage"
foreach ($p in $plans) {
    $appRg = "/subscriptions/$($p.SubscriptionId)/resourceGroups/$($p.ResourceGroup)/providers/Microsoft.Web"
    $plan  = Get-Arm "$appRg/serverfarms/$($p.Plan)?api-version=2023-12-01" $p.SubscriptionId
    $onPlan = (Get-Arm "$appRg/serverfarms/$($p.Plan)/sites?api-version=2023-12-01" $p.SubscriptionId).value | ForEach-Object { $_.name }
    foreach ($siteName in $p.Sites) {
        $site = Get-Arm "$appRg/sites/$($siteName)?api-version=2023-12-01" $p.SubscriptionId
        Say "$($site.name): plan $($plan.name) is $($plan.sku.name)"
    }
    $others = @($onPlan | Where-Object { $p.Sites -notcontains $_ })
    if ($others.Count -gt 0) {
        Write-Warning "Scaling $($plan.name) affects other apps on it: $($others -join ', ')."
    }
}

Step "Resource providers"
foreach ($ns in 'Microsoft.Automation', 'Microsoft.Insights') {
    $state = (Invoke-Az provider show --namespace $ns --subscription $SubscriptionId --query registrationState -o tsv).Trim()
    Say "$ns : $state"
    if ($state -ne 'Registered') {
        if ($Apply) { Invoke-Az provider register --namespace $ns --subscription $SubscriptionId --wait | Out-Null; Say "registered $ns" }
        else { Say "would register $ns" }
    }
}

Step "Automation account '$AutomationAccountName'"
$accounts = Invoke-Az resource list --subscription $SubscriptionId --resource-type Microsoft.Automation/automationAccounts -o json | ConvertFrom-Json
$exists = @($accounts | ForEach-Object { $_ } | Where-Object { $_.name -eq $AutomationAccountName -and $_.resourceGroup -eq $ResourceGroup }).Count -gt 0
if ($exists) { Say "already exists" }
else {
    Send-Arm put "$($aaId)?$aaApi" @{
        location   = $Location
        identity   = @{ type = 'SystemAssigned' }
        properties = @{ sku = @{ name = 'Basic' } }
    }
}

$principalId = $null
if ($exists -or $Apply) {
    $principalId = (Get-Arm "$($aaId)?$aaApi").identity.principalId
    if (-not $principalId) { throw "'$AutomationAccountName' has no system-assigned identity. Enable it and run again." }
    Say "identity principalId: $principalId"
}

Step "Role assignments"
foreach ($app in $plans) {
    $web = "/subscriptions/$($app.SubscriptionId)/resourceGroups/$($app.ResourceGroup)/providers/Microsoft.Web"
    $wanted = @(@{ role = 'Web Plan Contributor'; scope = "$web/serverfarms/$($app.Plan)" }) +
        @($app.Sites | ForEach-Object { @{ role = 'Website Contributor'; scope = "$web/sites/$_" } })
    foreach ($w in $wanted) {
        if (-not $Apply) { Say "would ensure '$($w.role)' on $($w.scope)"; continue }
        # A new identity can take a while to be visible to role assignment.
        for ($try = 1; ; $try++) {
            try {
                Invoke-Az role assignment create --assignee-object-id $principalId --assignee-principal-type ServicePrincipal `
                    --role $w.role --scope $w.scope --subscription $app.SubscriptionId -o none | Out-Null
                break
            } catch { if ($try -ge 5) { throw }; Start-Sleep -Seconds 15 }
        }
        Say "ensured '$($w.role)' on $($w.scope)"
    }
}

Step "Variable 'ScalerApps'"
# The REST API expects the value JSON-encoded: a string variable is a quoted string.
Send-Arm put "$aaId/variables/ScalerApps?$aaApi" @{
    name       = 'ScalerApps'
    properties = @{ isEncrypted = $false; value = (ConvertTo-Json -InputObject $appsJson) }
}

if ($v2) {
    Step "Variable 'ScalerState'"
    # What the runbook remembers: never written again once it exists.
    $stateVariable = if ($exists -or $Apply) { Find-Arm "$aaId/variables/ScalerState?$aaApi" } else { $null }
    if ($stateVariable) { Say "already exists (left as it is)" }
    else {
        Send-Arm put "$aaId/variables/ScalerState?$aaApi" @{
            name       = 'ScalerState'
            properties = @{ isEncrypted = $false; value = (ConvertTo-Json -InputObject '{}') }
        }
    }

    Step "Runtime environment '$RuntimeEnvironmentName' (PowerShell $RuntimeVersion, Az $AzVersion)"
    $environment = if ($exists -or $Apply) { Find-Arm "$aaId/runtimeEnvironments/$($RuntimeEnvironmentName)?$aaApi" } else { $null }
    if ($environment) { Say "already exists" }
    else {
        Send-Arm put "$aaId/runtimeEnvironments/$($RuntimeEnvironmentName)?$aaApi" @{
            name       = $RuntimeEnvironmentName
            location   = $Location
            properties = @{
                runtime         = @{ language = 'PowerShell'; version = $RuntimeVersion }
                defaultPackages = @{ Az = $AzVersion }
            }
        }
    }
}

Step "Runbook '$RunbookName'"
$runbookProperties = @{ runbookType = 'PowerShell72'; logProgress = $false; logVerbose = $false; draft = @{} }
if ($v2) { $runbookProperties = @{ runbookType = 'PowerShell'; runtimeEnvironment = $RuntimeEnvironmentName; logProgress = $false; logVerbose = $false; draft = @{} } }
# A new runtime environment may need a moment before a runbook can use it.
for ($try = 1; ; $try++) {
    try { Send-Arm put "$aaId/runbooks/$($RunbookName)?$aaApi" @{ location = $Location; properties = $runbookProperties }; break }
    catch { if (-not $Apply -or $try -ge 6) { throw }; Say "not ready, trying again in 20 seconds"; Start-Sleep -Seconds 20 }
}
if ($Apply) {
    Invoke-Az rest --method put --subscription $SubscriptionId --url "https://management.azure.com$aaId/runbooks/$RunbookName/draft/content?$aaApi" `
        --headers Content-Type=text/powershell --body "@$((Resolve-Path $RunbookPath).Path)" -o none | Out-Null
    Send-Arm post "$aaId/runbooks/$RunbookName/publish?$aaApi" $null
    for ($i = 0; $i -lt 20; $i++) {
        $state = (Get-Arm "$aaId/runbooks/$($RunbookName)?$aaApi").properties.state
        if ($state -eq 'Published') { break }
        Start-Sleep -Seconds 5
    }
    if ($state -ne 'Published') { throw "Runbook state is '$state', expected Published." }
    Say "published"
} else { Say "would upload $RunbookPath and publish it" }

Step "Schedules"
if (-not $WithSchedules) {
    Say "skipped (add -WithSchedules after the manual test)"
} else {
    $have = @(); $linked = @()
    if ($exists -or $Apply) {
        $have   = @((Get-Arm "$aaId/schedules?$aaApi").value | ForEach-Object { $_.name })
        $linked = @((Get-Arm "$aaId/jobSchedules?$aaApi").value |
                    ForEach-Object { "$($_.properties.schedule.name)|$($_.properties.runbook.name)" })
    }
    # Two schedulers must never act on the same plan: a schedule already linked to
    # another runbook is a stop, not something to add a second link to.
    $linkedAll = @(); if ($exists -or $Apply) { $linkedAll = @((Get-Arm "$aaId/jobSchedules?$aaApi").value) }
    $offset = [TimeSpan]::Parse($UtcOffset.TrimStart('+'))
    $wanted = @()
    foreach ($name in $scheduleNames) {
        $wanted += @{ name = "$name-up"; time = $UpTime; direction = 'Up'; schedule = $name }
        $wanted += @{ name = "$name-down"; time = $DownTime; direction = 'Down'; schedule = $name }
    }
    foreach ($s in $wanted) {
        $others = @($linkedAll | Where-Object { $_.properties.schedule.name -eq $s.name -and $_.properties.runbook.name -ne $RunbookName } |
                    ForEach-Object { $_.properties.runbook.name })
        if ($others.Count -gt 0) { throw "Schedule '$($s.name)' is already linked to runbook '$($others -join "', '")'. Two schedulers must not act on the same plan: remove that link first, or use other schedule names." }
    }
    foreach ($s in $wanted) {
        if ($have -contains $s.name) { Say "$($s.name) already exists (time not changed)" }
        else {
            $now = [DateTimeOffset]::UtcNow.ToOffset($offset)
            $start = New-Object DateTimeOffset ($now.Date.Add([TimeSpan]::Parse($s.time))), $offset
            while ($start -lt $now.AddMinutes(10)) { $start = $start.AddDays(1) }
            Say "$($s.name): $($s.time) $TimeZone, starting $($start.ToString('yyyy-MM-ddTHH:mm:sszzz'))"
            Send-Arm put "$aaId/schedules/$($s.name)?$aaApi" @{
                name       = $s.name
                properties = @{
                    startTime = $start.ToString('yyyy-MM-ddTHH:mm:sszzz')
                    frequency = 'Week'; interval = 1; timeZone = $TimeZone
                    advancedSchedule = @{ weekDays = $WeekDays }
                }
            }
        }
        if ($linked -contains "$($s.name)|$RunbookName") { Say "$($s.name) already linked" }
        else {
            $jobParameters = @{ Direction = $s.direction }
            if ($v2) { $jobParameters.Schedule = $s.schedule }
            Send-Arm put "$aaId/jobSchedules/$([guid]::NewGuid())?$aaApi" @{
                properties = @{
                    schedule   = @{ name = $s.name }
                    runbook    = @{ name = $RunbookName }
                    parameters = $jobParameters
                }
            }
        }
    }
}

Step "Notifications ($NotifyOn jobs -> $NotifyEmail)"
$groupId = "$rg/providers/Microsoft.Insights/actionGroups/$ActionGroupName"
Send-Arm put "$($groupId)?api-version=2023-01-01" @{
    location   = 'Global'
    properties = @{
        groupShortName = 'AzScaler'; enabled = $true
        emailReceivers = @(@{ name = 'email'; emailAddress = $NotifyEmail; useCommonAlertSchema = $false })
    }
}
$statuses = if ($NotifyOn -eq 'All') { '*' } else { 'Failed' }
Send-Arm put "$rg/providers/Microsoft.Insights/metricAlerts/$($AutomationAccountName)-jobs?api-version=2018-03-01" @{
    location   = 'global'
    properties = @{
        severity = 2; enabled = $true; scopes = @($aaId)
        evaluationFrequency = 'PT5M'; windowSize = 'PT5M'
        criteria = @{
            'odata.type' = 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
            allOf = @(@{
                criterionType = 'StaticThresholdCriterion'; name = 'Metric1'
                metricNamespace = 'Microsoft.Automation/automationAccounts'; metricName = 'TotalJob'
                operator = 'GreaterThanOrEqual'; threshold = 1; timeAggregation = 'Total'
                skipMetricValidation = $true   # a new account has no metric data yet
                dimensions = @(
                    @{ name = 'Runbook'; operator = 'Include'; values = @('*') },
                    @{ name = 'Status';  operator = 'Include'; values = @($statuses) }
                )
            })
        }
        actions = @(@{ actionGroupId = $groupId })
    }
}

Write-Host ""
if ($Apply) { Write-Host "Deployment finished." -ForegroundColor Green }
else { Write-Host "Preview finished. Nothing was changed." -ForegroundColor Yellow }
