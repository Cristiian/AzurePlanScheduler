<#
.SYNOPSIS
    Follows a runbook with a schedule through a change of runtime environment, on a
    TEST Automation account, using only the Azure CLI (REST calls). Works on Windows
    PowerShell 5.1.

.DESCRIPTION
    It answers one question: when a runbook is moved from the PowerShell 7.2
    environment to 7.6, do its schedule and the link to the schedule keep working?

    PREVIEW BY DEFAULT: without -Apply it only reads and reports what it would do.
    The active CLI subscription is never switched; every call names it.

    Stages, one run each:
      Prepare  A runbook like the scaler's (type PowerShell72, parameter Direction) is
               created, published and run once as a baseline.
      Migrate  A one-time schedule is created a few minutes ahead and linked to the
               runbook. The runbook is then moved to the new environment and published
               again. The script checks the link and waits for the schedule to start a
               job, which proves the link works on the new runtime.
      Cleanup  Deletes the link, the schedule and the runbook of this test.

    It touches only what it creates here, inside the Automation account. It grants no
    role and touches no App Service. Azure's answers for the move are not documented
    in detail, so each is shown; a refusal stops the script.

.EXAMPLE
    .\test-migration.ps1 -SubscriptionId <id> -ResourceGroup <rg> -AutomationAccountName <name>

.EXAMPLE
    .\test-migration.ps1 -SubscriptionId <id> -ResourceGroup <rg> -AutomationAccountName <name> -Stage Migrate -Apply
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $SubscriptionId,
    [Parameter(Mandatory = $true)] [string] $ResourceGroup,
    [Parameter(Mandatory = $true)] [string] $AutomationAccountName,

    [ValidateSet('Prepare', 'Migrate', 'Cleanup')] [string] $Stage = 'Prepare',
    [string] $Location        = 'eastus',
    [string] $OldEnvironment  = 'PowerShell-7.2',
    [string] $NewEnvironment  = 'PowerShell-7.6',
    [string] $RunbookName     = 'Test-Migration',
    [string] $ScheduleName    = 'migration-test',
    [string] $RunbookPath     = '',   # default: .\runbook\Test-Migration.ps1 next to this script
    # Azure needs a schedule to start at least five minutes ahead.
    [int]    $MinutesAhead    = 7,
    [switch] $Apply
)

$ErrorActionPreference = 'Stop'

function Step($m) { Write-Host ""; Write-Host "==> $m" -ForegroundColor Cyan }
function Say($m)  { Write-Host "    $m" }

# Runs az and stops on failure, showing what Azure answered. stderr is left alone
# (redirecting it breaks PS 5.1).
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
# Every call names the subscription, so the CLI's default is never involved.
function Get-Arm($path) {
    return (Invoke-Az rest --method get --subscription $SubscriptionId --url "https://management.azure.com$path" -o json | ConvertFrom-Json)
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

# Items of a list, so a missing item is an empty answer and not an error.
function Get-Items($path) { return @((Get-Arm $path).value | ForEach-Object { $_ }) }

function Wait-Job($job, $seconds) {
    $status = ''
    for ($i = 0; $i -lt ($seconds / 10); $i++) {
        Start-Sleep -Seconds 10
        $status = (Get-Arm "$aaId/jobs/$($job)?$api").properties.status
        Say "job status: $status"
        if ($status -in 'Completed', 'Failed', 'Stopped', 'Suspended') { break }
    }
    return $status
}

function Show-Job($job) {
    Write-Host "    Job output:" -ForegroundColor Cyan
    Invoke-Az rest --method get --subscription $SubscriptionId --url "https://management.azure.com$aaId/jobs/$job/output?$api"
    foreach ($s in @((Get-Items "$aaId/jobs/$job/streams?$api") | Where-Object { $_.properties.streamType -in 'Error', 'Warning' })) {
        Write-Host "    $($s.properties.streamType): $($s.properties.summary)" -ForegroundColor Yellow
    }
}

function Publish-Runbook($type, $environment) {
    $body = @{
        location   = $Location
        properties = @{ runbookType = $type; logProgress = $false; logVerbose = $false; draft = @{} }
    }
    if ($environment) { $body.properties.runtimeEnvironment = $environment }
    Send-Arm put "$aaId/runbooks/$($RunbookName)?$api" $body
    if (-not $Apply) { Say "would upload $RunbookPath and publish it"; return }
    Invoke-Az rest --method put --subscription $SubscriptionId --url "https://management.azure.com$aaId/runbooks/$RunbookName/draft/content?$api" `
        --headers Content-Type=text/powershell --body "@$((Resolve-Path $RunbookPath).Path)" -o none | Out-Null
    Send-Arm post "$aaId/runbooks/$RunbookName/publish?$api" $null
    for ($i = 0; $i -lt 20; $i++) {
        $runbook = Get-Arm "$aaId/runbooks/$($RunbookName)?$api"
        if ($runbook.properties.state -eq 'Published') { break }
        Start-Sleep -Seconds 5
    }
    if ($runbook.properties.state -ne 'Published') { throw "Runbook state is '$($runbook.properties.state)', expected Published." }
    Say "published; type $($runbook.properties.runbookType), environment '$($runbook.properties.runtimeEnvironment)'"
}

# --- Inputs -----------------------------------------------------------------
# Windows PowerShell 5.1 leaves $PSScriptRoot empty in parameter defaults under -File.
if (-not $RunbookPath) { $RunbookPath = Join-Path $PSScriptRoot 'runbook\Test-Migration.ps1' }
if (-not (Test-Path $RunbookPath)) { throw "Runbook not found: $RunbookPath" }

$aaId = "/subscriptions/$SubscriptionId/resourceGroups/$ResourceGroup/providers/Microsoft.Automation/automationAccounts/$AutomationAccountName"
$api  = 'api-version=2024-10-23'

if (-not $Apply) { Write-Host "PREVIEW: nothing will be changed. Add -Apply to run it." -ForegroundColor Yellow }

Step "Automation account '$AutomationAccountName'"
$account = Get-Arm "$($aaId)?$api"
Say "state $($account.properties.state), identity $($account.identity.type)"

Step "Runtime environments"
$environments = @(Get-Items "$aaId/runtimeEnvironments?$api" | ForEach-Object { $_.name })
Say ($environments -join ', ')
foreach ($needed in $OldEnvironment, $NewEnvironment) {
    if ($environments -notcontains $needed) { throw "Runtime environment '$needed' is missing in the account." }
}

$runbooks  = @(Get-Items "$aaId/runbooks?$api" | Where-Object { $_.name -eq $RunbookName })
$schedules = @(Get-Items "$aaId/schedules?$api" | Where-Object { $_.name -eq $ScheduleName })
$links     = @(Get-Items "$aaId/jobSchedules?$api" | Where-Object { $_.properties.runbook.name -eq $RunbookName })
Say "runbook '$RunbookName': $(if ($runbooks) { "exists, $($runbooks[0].properties.runbookType), environment '$($runbooks[0].properties.runtimeEnvironment)'" } else { 'not there' })"
Say "schedule '$ScheduleName': $(if ($schedules) { 'exists' } else { 'not there' }); links to the runbook: $($links.Count)"

if ($Stage -eq 'Prepare') {
    Step "Runbook '$RunbookName' on '$OldEnvironment', as the scaler is now (type PowerShell72)"
    if ($runbooks) { Say "already exists; its content is uploaded again" }
    Publish-Runbook 'PowerShell72' $null

    Step "Baseline job"
    if (-not $Apply) { Say "would run the runbook once with Direction=Baseline and print its output" }
    else {
        $job = [guid]::NewGuid().ToString()
        Send-Arm put "$aaId/jobs/$($job)?$api" @{ properties = @{ runbook = @{ name = $RunbookName }; parameters = @{ Direction = 'Baseline' } } }
        $status = Wait-Job $job 900
        Show-Job $job
        if ($status -ne 'Completed') { throw "The baseline job ended as '$status'." }
    }
}

if ($Stage -eq 'Migrate') {
    if (-not $runbooks -and $Apply) { throw "Run the Prepare stage first: the runbook does not exist." }

    Step "One-time schedule '$ScheduleName', starting $MinutesAhead minutes from now"
    $start = [DateTimeOffset]::UtcNow.AddMinutes($MinutesAhead)
    $startText = $start.ToString('yyyy-MM-ddTHH:mm:ss+00:00')
    if ($schedules) { Say "already exists; it is not changed" }
    else {
        Send-Arm put "$aaId/schedules/$($ScheduleName)?$api" @{
            name       = $ScheduleName
            properties = @{ startTime = $startText; frequency = 'OneTime'; timeZone = 'UTC' }
        }
    }

    Step "Link between the schedule and the runbook, with Direction=Up"
    if ($links) { Say "already linked" }
    else {
        Send-Arm put "$aaId/jobSchedules/$([guid]::NewGuid())?$api" @{
            properties = @{ schedule = @{ name = $ScheduleName }; runbook = @{ name = $RunbookName }; parameters = @{ Direction = 'Up' } }
        }
    }

    Step "Move the runbook to '$NewEnvironment' (type PowerShell)"
    try { Publish-Runbook 'PowerShell' $NewEnvironment }
    catch {
        if (-not $Apply) { throw }
        Write-Warning "The move with PUT was refused: $($_.Exception.Message)"
        throw
    }

    if ($Apply) {
        Step "After the move"
        $runbook = Get-Arm "$aaId/runbooks/$($RunbookName)?$api"
        Say "runbook: type $($runbook.properties.runbookType), environment '$($runbook.properties.runtimeEnvironment)', state $($runbook.properties.state)"
        $after = @(Get-Items "$aaId/jobSchedules?$api" | Where-Object { $_.properties.runbook.name -eq $RunbookName })
        Say "links to the runbook: $($after.Count)"
        foreach ($l in $after) {
            # The list has no name for a link; its id is in the properties.
            $detail = Get-Arm "$aaId/jobSchedules/$($l.properties.jobScheduleId)?$api"
            Say "  $($detail.properties.schedule.name) -> $($detail.properties.runbook.name), parameters: $(($detail.properties.parameters.PSObject.Properties | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join ', ')"
        }
        $schedule = Get-Arm "$aaId/schedules/$($ScheduleName)?$api"
        Say "schedule: enabled $($schedule.properties.isEnabled), next run $($schedule.properties.nextRun)"

        Step "Waiting for the schedule to start a job (about $MinutesAhead minutes)"
        $found = $null
        for ($i = 0; $i -lt 60 -and -not $found; $i++) {
            Start-Sleep -Seconds 10
            $found = Get-Items "$aaId/jobs?$api" |
                Where-Object { $_.properties.runbook.name -eq $RunbookName -and ([DateTimeOffset]$_.properties.creationTime) -ge $start.AddMinutes(-1) } |
                Select-Object -First 1
        }
        if (-not $found) { throw "No job started by the schedule within the wait. Check the schedule in the portal." }
        $status = Wait-Job $found.name 900
        Show-Job $found.name
        Write-Host ""
        if ($status -eq 'Completed') { Write-Host "RESULT: the schedule and its link kept working after the move." -ForegroundColor Green }
        else { Write-Host "RESULT: the scheduled job ended as '$status'." -ForegroundColor Red }
    }
}

if ($Stage -eq 'Cleanup') {
    Step "Removing what this test created (runbook, schedule and link)"
    foreach ($l in $links) { Send-Arm delete "$aaId/jobSchedules/$($l.properties.jobScheduleId)?$api" $null }
    if ($schedules) { Send-Arm delete "$aaId/schedules/$($ScheduleName)?$api" $null } else { Say "no schedule" }
    if ($runbooks)  { Send-Arm delete "$aaId/runbooks/$($RunbookName)?$api" $null }  else { Say "no runbook" }
}

Write-Host ""
if ($Apply) { Write-Host "Stage '$Stage' finished." -ForegroundColor Green }
else { Write-Host "Preview finished. Nothing was changed." -ForegroundColor Yellow }
