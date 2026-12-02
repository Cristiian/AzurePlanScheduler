<#
.SYNOPSIS
    Tries a PowerShell 7.x runtime in Azure Automation on a TEST subscription, using
    only the Azure CLI (REST calls). Works on Windows PowerShell 5.1.

.DESCRIPTION
    PREVIEW BY DEFAULT: without -Apply it only reads and reports what it would do.
    The active CLI subscription is never switched; every call names it.

    With -Apply it creates, in this order: the Microsoft.Automation provider
    registration (if needed), the Automation account with a system-assigned identity,
    a runtime environment, a small runbook that reports what the runtime offers, and
    one job that runs it. Then it prints the job's output.

    It creates no role assignment, schedule, variable or alert, and touches no App
    Service. Everything it creates is in the Automation account: -Remove deletes the
    account and with it all of that.

    The API version, the runtime version and the default Az package come from
    Microsoft's documentation and are still unconfirmed: this script is how they are
    confirmed. The first call Azure refuses stops the script and shows its answer.

.EXAMPLE
    # Preview
    .\test-runtime.ps1 -SubscriptionId <id> -ResourceGroup <rg> -AutomationAccountName <name>

.EXAMPLE
    # Create it and run the test job
    .\test-runtime.ps1 -SubscriptionId <id> -ResourceGroup <rg> -AutomationAccountName <name> -Apply

.EXAMPLE
    # One step at a time: register the provider, then stop
    .\test-runtime.ps1 -SubscriptionId <id> -ResourceGroup <rg> -AutomationAccountName <name> -Apply -Until Provider

.EXAMPLE
    # Delete the account when the test is over
    .\test-runtime.ps1 -SubscriptionId <id> -ResourceGroup <rg> -AutomationAccountName <name> -Remove -Apply
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $SubscriptionId,
    [Parameter(Mandatory = $true)] [string] $ResourceGroup,
    [Parameter(Mandatory = $true)] [string] $AutomationAccountName,

    [string] $Location                = 'eastus',
    [string] $RuntimeEnvironmentName  = 'PowerShell-7.6',
    [string] $RuntimeVersion          = '7.6',
    # The default Az package of PowerShell 7.6 according to the documentation.
    [string] $AzVersion               = '15.1.0',
    [string] $RunbookName             = 'Test-Runtime',
    [string] $RunbookPath             = '',   # default: .\runbook\Test-Runtime.ps1 next to this script
    # Stops after this step, to go one step at a time. Each run repeats the earlier steps
    # without changing what already exists.
    [ValidateSet('Provider', 'Account', 'Runtime', 'Runbook', 'Job')] [string] $Until = 'Job',
    [switch] $Remove,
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

# Ends the script when -Until names the step that has just finished.
function Stop-After($step) {
    if ($Until -ne $step) { return }
    Write-Host ""
    Write-Host "Stopped after '$step', as asked. Run again with a later -Until to go on." -ForegroundColor Yellow
    exit 0
}

# Single query parameter per URL: az is a .cmd file, so '&' would split the command.
# Every call names the subscription, so the CLI's default is never involved.
function Get-Arm($path) {
    return (Invoke-Az rest --method get --subscription $SubscriptionId --url "https://management.azure.com$path" -o json | ConvertFrom-Json)
}

# Null when Azure says the resource is not there.
function Find-Arm($path) {
    try { return (Get-Arm $path) } catch { return $null }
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
if (-not $RunbookPath) { $RunbookPath = Join-Path $PSScriptRoot 'runbook\Test-Runtime.ps1' }
if (-not (Test-Path $RunbookPath)) { throw "Runbook not found: $RunbookPath" }

$rg    = "/subscriptions/$SubscriptionId/resourceGroups/$ResourceGroup"
$aaId  = "$rg/providers/Microsoft.Automation/automationAccounts/$AutomationAccountName"
$api   = 'api-version=2024-10-23'

if (-not $Apply) { Write-Host "PREVIEW: nothing will be changed. Add -Apply to run it." -ForegroundColor Yellow }

Step "Subscription"
$subscription = Get-Arm "/subscriptions/$($SubscriptionId)?api-version=2022-12-01"
Say "state $($subscription.state), offer $($subscription.subscriptionPolicies.quotaId), spending limit $($subscription.subscriptionPolicies.spendingLimit)"
if ($subscription.state -ne 'Enabled') { throw "The subscription is not enabled." }

Step "Resource group '$ResourceGroup'"
$group = Find-Arm "$($rg)?api-version=2021-04-01"
if ($group) { Say "exists in $($group.location)" } else { throw "Resource group '$ResourceGroup' does not exist. Create it first." }

Step "Resource provider Microsoft.Automation"
$state = (Invoke-Az provider show --namespace Microsoft.Automation --subscription $SubscriptionId --query registrationState -o tsv).Trim()
Say $state

Step "Automation accounts in the subscription"
$accounts = @(Invoke-Az resource list --subscription $SubscriptionId --resource-type Microsoft.Automation/automationAccounts -o json | ConvertFrom-Json | ForEach-Object { $_ })
Say "$($accounts.Count) found: $((($accounts | ForEach-Object { "$($_.name) ($($_.location))" })) -join ', ')"
$existing = $accounts | Where-Object { $_.name -eq $AutomationAccountName -and $_.resourceGroup -eq $ResourceGroup }

if ($Remove) {
    Step "Remove '$AutomationAccountName'"
    if (-not $existing) { Say "it does not exist; nothing to remove"; return }
    Send-Arm delete "$($aaId)?$api" $null
    Write-Host ""
    if ($Apply) { Write-Host "Removed." -ForegroundColor Green } else { Write-Host "Preview finished. Nothing was changed." -ForegroundColor Yellow }
    return
}

if ($state -ne 'Registered') {
    if ($Apply) { Invoke-Az provider register --namespace Microsoft.Automation --subscription $SubscriptionId --wait | Out-Null; Say "registered Microsoft.Automation" }
    else { Say "would register Microsoft.Automation" }
}
Stop-After 'Provider'

Step "Automation account '$AutomationAccountName'"
if ($existing) { Say "already exists" }
else {
    Send-Arm put "$($aaId)?$api" @{
        location   = $Location
        identity   = @{ type = 'SystemAssigned' }
        properties = @{ sku = @{ name = 'Basic' } }
    }
}
Stop-After 'Account'

Step "Runtime environment '$RuntimeEnvironmentName' (PowerShell $RuntimeVersion, Az $AzVersion)"
$environment = if ($existing -or $Apply) { Find-Arm "$aaId/runtimeEnvironments/$($RuntimeEnvironmentName)?$api" } else { $null }
if ($environment) { Say "already exists" }
else {
    Send-Arm put "$aaId/runtimeEnvironments/$($RuntimeEnvironmentName)?$api" @{
        name       = $RuntimeEnvironmentName
        location   = $Location
        properties = @{
            runtime         = @{ language = 'PowerShell'; version = $RuntimeVersion }
            defaultPackages = @{ Az = $AzVersion }
        }
    }
}
if ($Apply) {
    $environment = Get-Arm "$aaId/runtimeEnvironments/$($RuntimeEnvironmentName)?$api"
    Say "runtime $($environment.properties.runtime.language) $($environment.properties.runtime.version); packages: $((@($environment.properties.defaultPackages.PSObject.Properties | ForEach-Object { "$($_.Name)=$($_.Value)" })) -join ', ')"
}
Stop-After 'Runtime'

Step "Runbook '$RunbookName'"
# The environment may need a moment before a runbook can use it.
for ($try = 1; ; $try++) {
    try {
        Send-Arm put "$aaId/runbooks/$($RunbookName)?$api" @{
            location   = $Location
            properties = @{ runbookType = 'PowerShell'; runtimeEnvironment = $RuntimeEnvironmentName; logProgress = $false; logVerbose = $false; draft = @{} }
        }
        break
    } catch { if (-not $Apply -or $try -ge 6) { throw }; Say "not ready, trying again in 20 seconds"; Start-Sleep -Seconds 20 }
}
if ($Apply) {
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
} else { Say "would upload $RunbookPath and publish it" }
Stop-After 'Runbook'

Step "One job"
if (-not $Apply) { Say "would start '$RunbookName' once and print its output"; }
else {
    $job = [guid]::NewGuid().ToString()
    Send-Arm put "$aaId/jobs/$($job)?$api" @{ properties = @{ runbook = @{ name = $RunbookName } } }
    $status = ''
    for ($i = 0; $i -lt 90; $i++) {
        Start-Sleep -Seconds 10
        $status = (Get-Arm "$aaId/jobs/$($job)?$api").properties.status
        Say "status: $status"
        if ($status -in 'Completed', 'Failed', 'Stopped', 'Suspended') { break }
    }
    Write-Host ""
    Write-Host "Job output:" -ForegroundColor Cyan
    Invoke-Az rest --method get --subscription $SubscriptionId --url "https://management.azure.com$aaId/jobs/$job/output?$api"
    $streams = @((Get-Arm "$aaId/jobs/$job/streams?$api").value | Where-Object { $_.properties.streamType -in 'Error', 'Warning' })
    foreach ($s in $streams) { Write-Host "$($s.properties.streamType): $($s.properties.summary)" -ForegroundColor Yellow }
    if ($status -ne 'Completed') { throw "The job ended as '$status'." }
}

Write-Host ""
if ($Apply) { Write-Host "Test finished. Remove the account with -Remove -Apply when it is no longer needed." -ForegroundColor Green }
else { Write-Host "Preview finished. Nothing was changed." -ForegroundColor Yellow }
