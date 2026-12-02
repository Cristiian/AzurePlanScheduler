<#
.SYNOPSIS
    Reports which runtime ran it and the Direction it was given. Changes nothing.

.DESCRIPTION
    Run by test-migration.ps1 on a test account, with the same parameter the scaler's
    schedules pass, to follow a runbook through a change of runtime environment.
#>
param([string] $Direction = 'none')

"Direction: $Direction"
"PowerShell: $($PSVersionTable.PSVersion)"
