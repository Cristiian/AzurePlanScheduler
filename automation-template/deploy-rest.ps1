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
    [string] $RunbookName = 'Scale-AppServicePlan',
    [string] $RunbookPath = '',   # default: .\runbook\ next to this script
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
function Get-Arm($path) {
    return (Invoke-Az rest --method get --url "https://management.azure.com$path" -o json | ConvertFrom-Json)
}

function Send-Arm($method, $path, $body) {
    if (-not $Apply) { Say "would $($method.ToUpper()) $path"; return }
    $a = @('rest', '--method', $method, '--url', "https://management.azure.com$path", '-o', 'none')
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
if (-not $RunbookPath) { $RunbookPath = Join-Path $PSScriptRoot 'runbook\Scale-AppServicePlan.ps1' }
if (-not (Test-Path $AppsConfigPath)) { throw "Apps config not found: $AppsConfigPath" }
if (-not (Test-Path $RunbookPath))    { throw "Runbook not found: $RunbookPath" }
$parsed = Get-Content -Raw $AppsConfigPath | ConvertFrom-Json
$apps = @($parsed | ForEach-Object { $_ })

$rg     = "/subscriptions/$SubscriptionId/resourceGroups/$ResourceGroup"
$aaId   = "$rg/providers/Microsoft.Automation/automationAccounts/$AutomationAccountName"
$aaApi  = 'api-version=2023-11-01'

if (-not $Apply) { Write-Host "PREVIEW: nothing will be changed. Add -Apply to deploy." -ForegroundColor Yellow }

Step "Checking the apps to manage"
foreach ($app in $apps) {
    $appRg = "/subscriptions/$($app.SubscriptionId)/resourceGroups/$($app.ResourceGroup)/providers/Microsoft.Web"
    $plan  = Get-Arm "$appRg/serverfarms/$($app.Plan)?api-version=2023-12-01"
    $site  = Get-Arm "$appRg/sites/$($app.Site)?api-version=2023-12-01"
    Say "$($site.name): plan $($plan.name) is $($plan.sku.name), apps on plan: $($plan.properties.numberOfSites)"
    if ($plan.properties.numberOfSites -gt 1) {
        Write-Warning "Scaling $($plan.name) affects every app on it."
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
foreach ($app in $apps) {
    $web = "/subscriptions/$($app.SubscriptionId)/resourceGroups/$($app.ResourceGroup)/providers/Microsoft.Web"
    $wanted = @(
        @{ role = 'Web Plan Contributor'; scope = "$web/serverfarms/$($app.Plan)" },
        @{ role = 'Website Contributor';  scope = "$web/sites/$($app.Site)" }
    )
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
$appsJson = ConvertTo-Json -InputObject $apps -Depth 8 -Compress
# The REST API expects the value JSON-encoded: a string variable is a quoted string.
Send-Arm put "$aaId/variables/ScalerApps?$aaApi" @{
    name       = 'ScalerApps'
    properties = @{ isEncrypted = $false; value = (ConvertTo-Json -InputObject $appsJson) }
}

Step "Runbook '$RunbookName'"
Send-Arm put "$aaId/runbooks/$($RunbookName)?$aaApi" @{
    location   = $Location
    properties = @{ runbookType = 'PowerShell72'; logProgress = $false; logVerbose = $false; draft = @{} }
}
if ($Apply) {
    Invoke-Az rest --method put --url "https://management.azure.com$aaId/runbooks/$RunbookName/draft/content?$aaApi" `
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
    $offset = [TimeSpan]::Parse($UtcOffset.TrimStart('+'))
    foreach ($s in @(@{ name = 'weekday-up'; time = $UpTime; direction = 'Up' },
                     @{ name = 'weekday-down'; time = $DownTime; direction = 'Down' })) {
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
            Send-Arm put "$aaId/jobSchedules/$([guid]::NewGuid())?$aaApi" @{
                properties = @{
                    schedule   = @{ name = $s.name }
                    runbook    = @{ name = $RunbookName }
                    parameters = @{ Direction = $s.direction }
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
