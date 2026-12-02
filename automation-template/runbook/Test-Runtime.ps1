<#
.SYNOPSIS
    Reports what the Azure Automation runtime offers. Changes nothing.

.DESCRIPTION
    Run by test-runtime.ps1 on a test account, to check a PowerShell runtime before the
    scaler is moved to it. Every line is a fact about the runtime; failures are printed,
    not thrown, so one missing piece does not hide the others.
#>
$ErrorActionPreference = 'Continue'

function Try-Line($what, [scriptblock] $action) {
    try { "$what : $(& $action)" } catch { "$what : FAILED $($_.Exception.Message)" }
}

Try-Line 'PowerShell' { "$($PSVersionTable.PSVersion) ($($PSVersionTable.PSEdition))" }
Try-Line 'Operating system' { [System.Runtime.InteropServices.RuntimeInformation]::OSDescription }

foreach ($name in 'Az', 'Az.Accounts', 'Az.Resources', 'Az.Websites', 'Az.Automation') {
    Try-Line "Module $name" {
        $found = Get-Module -ListAvailable -Name $name | Sort-Object Version -Descending | Select-Object -First 1
        if ($found) { $found.Version.ToString() } else { 'not found' }
    }
}

foreach ($command in 'Connect-AzAccount', 'Invoke-AzRestMethod', 'Disable-AzContextAutosave') {
    Try-Line "Command $command" { [bool](Get-Command $command -ErrorAction SilentlyContinue) }
}

# The managed identity, as the scaler signs in. A new account has no role anywhere.
Try-Line 'Disable-AzContextAutosave' { Disable-AzContextAutosave -Scope Process | Out-Null; 'done' }
Try-Line 'Connect-AzAccount -Identity' {
    $connection = Connect-AzAccount -Identity -ErrorAction Stop
    "signed in as $($connection.Context.Account.Type)"
}

# One read that needs no role. Any HTTP answer proves the cmdlet works on this runtime.
Try-Line 'Invoke-AzRestMethod GET /tenants' {
    $answer = Invoke-AzRestMethod -Method GET -Uri 'https://management.azure.com/tenants?api-version=2022-12-01' -ErrorAction Stop
    "HTTP $($answer.StatusCode)"
}
