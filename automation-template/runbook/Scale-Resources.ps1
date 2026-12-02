param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Up', 'Down')]
    [string] $Direction,

    # The schedule that started the job. Only resources with this schedule are acted on.
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string] $Schedule,

    # Resource types to act on, separated by commas. Empty means all of them.
    [string] $Kinds = ''
)

# Runbook version 2: scales the resources listed in the Automation variable
# 'ScalerApps'. The format is described in ui-draft/DESIGN.md ("ScalerApps format
# (version 2)") and shown in automation-template/apps.v2.example.json.
#
# It targets PowerShell 7.6 and stays valid on 5.1, so the tests can run on either.
# The decisions take plain objects and touch no Azure. The tests in
# tests/Scale-Resources.Tests.ps1 read the functions out of this file, without
# running the job, and replace the Azure calls with fakes.

$ErrorActionPreference = 'Stop'
$ApiVersion = '2023-12-01'
$ArmBase    = 'https://management.azure.com'

$KnownTypes = @('AppServicePlan')
$OtherTiers = @('Skip', 'RestoreLater', 'Apply')

# ---------------------------------------------------------------- decisions

function Test-SameSku($a, $b) {
    return ([string]$a).Trim().ToLowerInvariant() -eq ([string]$b).Trim().ToLowerInvariant()
}

function Test-AlwaysOnSupported($tier) {
    return @('free', 'shared') -notcontains ([string]$tier).Trim().ToLowerInvariant()
}

function Get-ResourceKey($resource) {
    return ('{0}/{1}/{2}' -f $resource.SubscriptionId, $resource.ResourceGroup, $resource.Plan).ToLowerInvariant()
}

# Returns the problems found in a parsed variable; an empty list means it is usable.
function Test-ScalerConfig($config) {
    $problems = New-Object System.Collections.Generic.List[string]

    if ($null -eq $config -or $config -is [array] -or $null -eq $config.Version) {
        $problems.Add("ScalerApps uses the version 1 format (a list of apps). Runbook version 2 does not read it: publish the version 2 variable that the app writes.")
        return $problems.ToArray()
    }
    if ($config.Version -ne 2) {
        $problems.Add("ScalerApps is version $($config.Version); this runbook reads version 2 only.")
        return $problems.ToArray()
    }
    if ($null -eq $config.Resources -or @($config.Resources).Count -eq 0) {
        $problems.Add("ScalerApps has no resources.")
        return $problems.ToArray()
    }

    $seen = @{}
    $number = 0
    foreach ($r in @($config.Resources)) {
        $number++
        $name = "Resource $number"
        if ([string]::IsNullOrWhiteSpace($r.Type)) { $problems.Add("$name has no Type."); continue }
        if ([string]::IsNullOrWhiteSpace($r.Schedule)) { $problems.Add("$name ($($r.Type)) has no Schedule.") }
        if ($KnownTypes -notcontains $r.Type) { continue }   # reported as skipped when it runs

        $name = "Resource $number ($($r.Plan))"
        foreach ($field in 'SubscriptionId', 'ResourceGroup', 'Plan') {
            if ([string]::IsNullOrWhiteSpace($r.$field)) { $problems.Add("$name has no $field.") }
        }
        if ($null -ne $r.OtherTier -and $OtherTiers -notcontains $r.OtherTier) {
            $problems.Add("$name has OtherTier '$($r.OtherTier)'; use Skip, RestoreLater or Apply.")
        }

        $sites = @($r.Sites)
        if ($sites.Count -eq 0 -or $null -eq $r.Sites) {
            $problems.Add("$name has no Sites.")
        }
        else {
            foreach ($s in $sites) {
                if ([string]::IsNullOrWhiteSpace($s.Name)) { $problems.Add("$name has a site with no Name.") }
            }
        }

        foreach ($side in 'Up', 'Down') {
            $part = $r.$side
            if ($null -eq $part -or [string]::IsNullOrWhiteSpace($part.Sku) -or [string]::IsNullOrWhiteSpace($part.Tier)) {
                $problems.Add("$name needs $side with Sku and Tier.")
            }
        }
        if ($null -ne $r.Up -and $null -ne $r.Down -and (Test-SameSku $r.Up.Sku $r.Down.Sku)) {
            $problems.Add("$name has the same Sku in Up and Down.")
        }
        if ($null -ne $r.Up -and $null -ne $r.Up.Instances) {
            $count = 0
            if (-not [int]::TryParse([string]$r.Up.Instances, [ref]$count) -or $count -lt 1) {
                $problems.Add("$name has Up.Instances '$($r.Up.Instances)'; use a whole number of 1 or more.")
            }
        }

        $key = Get-ResourceKey $r
        if ($seen.ContainsKey($key)) { $problems.Add("$name appears more than once; a plan is listed once, with all its apps in Sites.") }
        $seen[$key] = $true
    }
    return $problems.ToArray()
}

# What to do with one plan. $Current is the sku name read just now; $HasSaved says
# a copy of an earlier tier exists (RestoreLater). Action is one of:
#   Nothing, EnsureAlwaysOn, ScaleUp, RestoreSaved, ScaleDown, SaveAndScaleDown, Report
function Get-PlanDecision($Direction, $Current, $Up, $Down, $OtherTier, $HasSaved) {
    if (-not $OtherTier) { $OtherTier = 'Skip' }
    $atUp   = Test-SameSku $Current $Up.Sku
    $atDown = Test-SameSku $Current $Down.Sku

    if ($Direction -eq 'Up') {
        if ($atUp)   { return @{ Action = 'EnsureAlwaysOn'; Reason = "Already on $($Up.Sku)" } }
        if ($atDown) {
            if ($OtherTier -eq 'RestoreLater' -and $HasSaved) { return @{ Action = 'RestoreSaved'; Reason = "Restoring the tier saved before $($Down.Sku)" } }
            return @{ Action = 'ScaleUp'; Reason = '' }
        }
        if ($OtherTier -eq 'Apply') { return @{ Action = 'ScaleUp'; Reason = "Was on $Current; OtherTier is Apply" } }
        return @{ Action = 'Report'; Reason = "On $Current, neither $($Up.Sku) nor $($Down.Sku); OtherTier is $OtherTier" }
    }

    if ($atDown) { return @{ Action = 'Nothing'; Reason = "Already on $($Down.Sku)" } }
    if ($atUp)   { return @{ Action = 'ScaleDown'; Reason = '' } }
    if ($OtherTier -eq 'Apply')        { return @{ Action = 'ScaleDown'; Reason = "Was on $Current; OtherTier is Apply" } }
    if ($OtherTier -eq 'RestoreLater') { return @{ Action = 'SaveAndScaleDown'; Reason = "Was on $Current; saved to restore at scale up" } }
    return @{ Action = 'Report'; Reason = "On $Current, neither $($Up.Sku) nor $($Down.Sku); OtherTier is $OtherTier" }
}

# Reasons why the plan cannot go to the Down tier. Built from what Azure returned:
#   $Plan      the plan (properties.numberOfWorkers or sku.capacity)
#   $PlanSites the names of every app on the plan
#   $Info      one entry per listed site: Name, HostNames (name and ssl state),
#              SubnetId, SlotCount
function Get-DownBlockers($Down, $Listed, $Plan, $PlanSites, $Info) {
    $blockers = New-Object System.Collections.Generic.List[string]
    $listedNames = @($Listed | ForEach-Object { $_.Name.ToLowerInvariant() })

    foreach ($name in @($PlanSites)) {
        if ($listedNames -notcontains ([string]$name).ToLowerInvariant()) {
            $blockers.Add("'$name' is on the plan but not in the list, and the change would affect it")
        }
    }

    $tier = ([string]$Down.Tier).ToLowerInvariant()
    if ($tier -ne 'free' -and $tier -ne 'shared') { return $blockers.ToArray() }

    $workers = [int]$Plan.Workers
    if ($workers -gt 1) { $blockers.Add("the plan has $workers instances and $($Down.Sku) allows one") }

    foreach ($i in @($Info)) {
        if ($i.SlotCount -gt 0) { $blockers.Add("'$($i.Name)' has $($i.SlotCount) deployment slot(s)") }
        if ($i.SubnetId)        { $blockers.Add("'$($i.Name)' has virtual network integration") }
        foreach ($h in @($i.HostNames)) {
            if ($h.Name -match '\.(scm\.)?azurewebsites\.net$') { continue }
            $bound = $h.SslState -and $h.SslState -ne 'Disabled'
            if ($tier -eq 'free' -or $bound) {
                $what = if ($bound) { 'a custom domain with a TLS binding' } else { 'a custom domain' }
                $blockers.Add("'$($i.Name)' has $what ($($h.Name))")
            }
        }
    }
    return $blockers.ToArray()
}

function New-Result($Resource, $Outcome, $Reason, $Before, $After) {
    return [ordered]@{
        Schedule       = $Schedule
        Direction      = $Direction
        Type           = $Resource.Type
        Resource       = $Resource.Plan
        SubscriptionId = $Resource.SubscriptionId
        Outcome        = $Outcome
        Reason         = $Reason
        Before         = $Before
        After          = $After
    }
}

function Format-Plan($sku, $workers) {
    if ($workers) { return "$sku x$workers" }
    return "$sku"
}

# ---------------------------------------------------------------- Azure calls
# Invoke-AzRestMethod with -Uri (an absolute URL), not -Path: some Az.Accounts
# versions encode the '?' in -Path and drop api-version.

function Invoke-Arm($Method, $Path, $Body) {
    $sep = if ($Path.Contains('?')) { '&' } else { '?' }
    $uri = "$ArmBase$Path${sep}api-version=$ApiVersion"
    if ($null -ne $Body) {
        $r = Invoke-AzRestMethod -Method $Method -Uri $uri -Payload ($Body | ConvertTo-Json -Depth 6)
    }
    else {
        $r = Invoke-AzRestMethod -Method $Method -Uri $uri
    }
    if ($r.StatusCode -ge 300) { throw "$Method $Path failed ($($r.StatusCode)): $($r.Content)" }
    if ($r.Content) { return $r.Content | ConvertFrom-Json }
}

function Get-PlanPath($r) {
    return "/subscriptions/$($r.SubscriptionId)/resourceGroups/$($r.ResourceGroup)/providers/Microsoft.Web/serverfarms/$($r.Plan)"
}

function Get-SitePath($r, $site) {
    return "/subscriptions/$($r.SubscriptionId)/resourceGroups/$($r.ResourceGroup)/providers/Microsoft.Web/sites/$site"
}

function Get-PlanState($r) {
    $p = Invoke-Arm GET (Get-PlanPath $r)
    $workers = if ($p.sku.capacity) { [int]$p.sku.capacity } else { [int]$p.properties.numberOfWorkers }
    return @{ Sku = $p.sku.name; Tier = $p.sku.tier; Workers = $workers }
}

function Set-PlanSku($r, $sku, $tier, $instances) {
    $s = @{ name = $sku; tier = $tier }
    if ($instances) { $s.capacity = [int]$instances }
    Invoke-Arm PATCH (Get-PlanPath $r) @{ sku = $s } | Out-Null
}

function Get-AlwaysOn($r, $site) {
    $c = Invoke-Arm GET "$(Get-SitePath $r $site)/config/web"
    return [bool]$c.properties.alwaysOn
}

function Set-AlwaysOn($r, $site, $value) {
    Invoke-Arm PATCH "$(Get-SitePath $r $site)/config/web" @{ properties = @{ alwaysOn = $value } } | Out-Null
}

function Get-PlanSiteNames($r) {
    $list = Invoke-Arm GET "$(Get-PlanPath $r)/sites"
    return @($list.value | ForEach-Object { $_.name })
}

function Get-SiteInfo($r, $site) {
    $s = Invoke-Arm GET (Get-SitePath $r $site)
    $slots = Invoke-Arm GET "$(Get-SitePath $r $site)/slots"
    return @{
        Name      = $site
        HostNames = @($s.properties.hostNameSslStates | ForEach-Object { @{ Name = $_.name; SslState = $_.sslState } })
        SubnetId  = $s.properties.virtualNetworkSubnetId
        SlotCount = @($slots.value).Count
    }
}

# What the runbook remembers lives in the variable 'ScalerState', a JSON object with
# one entry per plan (by resource key):
#   Restore  the tier a plan was on before RestoreLater scaled it down, or null
#   History  the settings before each change, newest last, at most $HistoryLimit
# The variable must exist (the deployment creates it as {}).
$HistoryLimit = 10

function Get-StateEntry($state, $key) {
    $entry = $state.PSObject.Properties[$key]
    if ($entry) { return $entry.Value }
    $new = [pscustomobject]@{ Restore = $null; History = @() }
    $state | Add-Member -NotePropertyName $key -NotePropertyValue $new
    return $new
}

# Adds one snapshot and drops the oldest beyond the limit.
function Add-StateHistory($state, $key, $snapshot) {
    $entry = Get-StateEntry $state $key
    $history = @($entry.History) + @($snapshot)
    if ($history.Count -gt $HistoryLimit) { $history = $history[($history.Count - $HistoryLimit)..($history.Count - 1)] }
    $entry.History = @($history)
}

# Keeps a copy of the tier to restore. An earlier copy that was never restored is
# the good one: it is not overwritten. Returns whether this copy was stored.
function Set-StateRestore($state, $key, $copy) {
    $entry = Get-StateEntry $state $key
    if ($entry.Restore) { return $false }
    $entry.Restore = $copy
    return $true
}

function Clear-StateRestore($state, $key) {
    (Get-StateEntry $state $key).Restore = $null
}

function Read-ScalerState {
    $raw = Get-AutomationVariable -Name 'ScalerState'
    if (-not $raw) { throw "Automation variable 'ScalerState' is missing; create it with the value {}." }
    return (ConvertFrom-Json -InputObject $raw)
}

function Write-ScalerState($state) {
    Set-AutomationVariable -Name 'ScalerState' -Value ($state | ConvertTo-Json -Depth 8 -Compress)
}

# Saves the settings of a plan and its listed sites before a change. It throws if it
# cannot, and the caller then changes nothing.
function Save-Snapshot($r, $plan, $alwaysOn) {
    $state = Read-ScalerState
    Add-StateHistory $state (Get-ResourceKey $r) ([pscustomobject]@{
        At        = [DateTime]::UtcNow.ToString('o')
        Direction = $Direction
        Schedule  = $Schedule
        Sku       = $plan.Sku
        Tier      = $plan.Tier
        Instances = $plan.Workers
        Sites     = @($alwaysOn.Keys | Sort-Object | ForEach-Object { [pscustomobject]@{ Name = $_; AlwaysOn = [bool]$alwaysOn[$_] } })
    })
    Write-ScalerState $state
}

function Get-SitesAlwaysOn($r) {
    $map = @{}
    foreach ($s in @($r.Sites)) { $map[$s.Name] = Get-AlwaysOn $r $s.Name }
    return $map
}

# ---------------------------------------------------------------- one plan

# Puts Always On on for every listed site that asks for it. A site that fails does
# not stop the others; the failures come back.
function Set-SitesAlwaysOn($r) {
    $failed = @()
    foreach ($s in @($r.Sites)) {
        if ($s.AlwaysOn -eq $false) { continue }
        try { if (-not (Get-AlwaysOn $r $s.Name)) { Set-AlwaysOn $r $s.Name $true } }
        catch { $failed += "Always On on '$($s.Name)': $($_.Exception.Message)" }
    }
    return $failed
}

function Wait-PlanSku($r, $sku) {
    for ($i = 0; $i -lt 6; $i++) {
        if (Test-SameSku (Get-PlanState $r).Sku $sku) { return }
        Start-Sleep -Seconds 10
    }
}

function Invoke-ScaleUp($r, $target, $before, $plan) {
    try { Save-Snapshot $r $plan (Get-SitesAlwaysOn $r) }
    catch { return New-Result $r 'Failed' "Nothing was changed: the settings could not be saved. $($_.Exception.Message)" $before $before }
    Set-PlanSku $r $target.Sku $target.Tier $target.Instances
    if (-not (Test-AlwaysOnSupported $target.Tier)) { return New-Result $r 'Changed' '' $before (Format-Plan $target.Sku $target.Instances) }

    # The plan must finish provisioning the paid tier before Always On is accepted.
    Wait-PlanSku $r $target.Sku
    $failed = @(Set-SitesAlwaysOn $r)
    $after = Format-Plan $target.Sku $target.Instances
    if ($failed.Count -gt 0) { return New-Result $r 'Failed' ("The tier changed but " + ($failed -join '; ')) $before $after }
    return New-Result $r 'Changed' '' $before $after
}

function Invoke-ScaleDown($r, $before) {
    $info = @()
    foreach ($s in @($r.Sites)) { $info += Get-SiteInfo $r $s.Name }
    $planSites = Get-PlanSiteNames $r
    $plan = Get-PlanState $r
    $blockers = @(Get-DownBlockers $r.Down $r.Sites $plan $planSites $info)
    if ($blockers.Count -gt 0) { return New-Result $r 'Skipped' ("Blocked: " + ($blockers -join '; ')) $before $before }

    # Save the settings, then turn Always On off and change the tier. A refused tier
    # change puts Always On back, so a rejected change never leaves it off.
    $alwaysOn = Get-SitesAlwaysOn $r
    try { Save-Snapshot $r $plan $alwaysOn }
    catch { return New-Result $r 'Failed' "Nothing was changed: the settings could not be saved. $($_.Exception.Message)" $before $before }
    $turnedOff = @()
    foreach ($s in @($r.Sites)) {
        if ($s.AlwaysOn -eq $false) { continue }
        if ($alwaysOn[$s.Name]) {
            Set-AlwaysOn $r $s.Name $false
            $turnedOff += $s.Name
        }
    }
    try {
        Set-PlanSku $r $r.Down.Sku $r.Down.Tier $null
    }
    catch {
        $reason = "The tier change was refused: $($_.Exception.Message)"
        foreach ($name in $turnedOff) {
            try { Set-AlwaysOn $r $name $true }
            catch { $reason += " Always On could not be put back on '$name': $($_.Exception.Message)" }
        }
        return New-Result $r 'Failed' $reason $before $before
    }
    return New-Result $r 'Changed' '' $before (Format-Plan $r.Down.Sku 1)
}

function Invoke-PlanResource($r) {
    $key = Get-ResourceKey $r
    $plan = Get-PlanState $r
    $before = Format-Plan $plan.Sku $plan.Workers
    $saved = if ($r.OtherTier -eq 'RestoreLater') { (Get-StateEntry (Read-ScalerState) $key).Restore } else { $null }

    $d = Get-PlanDecision $Direction $plan.Sku $r.Up $r.Down $r.OtherTier ([bool]$saved)
    switch ($d.Action) {
        'Nothing'  { return New-Result $r 'Unchanged' $d.Reason $before $before }
        'Report'   { return New-Result $r 'Skipped' $d.Reason $before $before }
        'EnsureAlwaysOn' {
            if (-not (Test-AlwaysOnSupported $r.Up.Tier)) { return New-Result $r 'Unchanged' $d.Reason $before $before }
            $failed = @(Set-SitesAlwaysOn $r)
            if ($failed.Count -gt 0) { return New-Result $r 'Failed' ($failed -join '; ') $before $before }
            return New-Result $r 'Unchanged' $d.Reason $before $before
        }
        'ScaleUp' { $res = Invoke-ScaleUp $r $r.Up $before $plan }
        'RestoreSaved' {
            $res = Invoke-ScaleUp $r @{ Sku = $saved.Sku; Tier = $saved.Tier; Instances = $saved.Instances } $before $plan
            if ($res.Outcome -ne 'Failed') {
                # A copy left behind would restore the old tier again at the next scale up.
                try { $state = Read-ScalerState; Clear-StateRestore $state $key; Write-ScalerState $state }
                catch { $res = New-Result $r 'Failed' "The tier was restored but its saved copy could not be cleared: $($_.Exception.Message)" $before $res.After }
            }
        }
        'ScaleDown' { $res = Invoke-ScaleDown $r $before }
        'SaveAndScaleDown' {
            $res = Invoke-ScaleDown $r $before
            if ($res.Outcome -eq 'Changed') {
                try {
                    $state = Read-ScalerState
                    $stored = Set-StateRestore $state $key ([pscustomobject]@{ Sku = $plan.Sku; Tier = $plan.Tier; Instances = $plan.Workers; SavedAt = [DateTime]::UtcNow.ToString('o') })
                    Write-ScalerState $state
                    if (-not $stored) { $res.Reason = "Kept the copy saved earlier; $($plan.Sku) is in the history only" }
                }
                catch { $res = New-Result $r 'Failed' "The tier changed but the copy to restore could not be saved: $($_.Exception.Message)" $before $res.After }
            }
        }
    }
    if ($d.Reason -and -not $res.Reason) { $res.Reason = $d.Reason }
    return $res
}

# ---------------------------------------------------------------- the job

function Invoke-ScalerJob {
    $raw = Get-AutomationVariable -Name 'ScalerApps'
    if (-not $raw) { throw "Automation variable 'ScalerApps' is empty or missing." }
    try { $config = ConvertFrom-Json -InputObject $raw }
    catch { throw "Automation variable 'ScalerApps' is not valid JSON: $($_.Exception.Message)" }

    $problems = @(Test-ScalerConfig $config)
    if ($problems.Count -gt 0) { throw ("ScalerApps is not usable, nothing was changed:`n" + ($problems -join "`n")) }

    $mine = @($config.Resources | Where-Object { $_.Schedule -eq $Schedule })
    if ($mine.Count -eq 0) { throw "ScalerApps has no resources for the schedule '$Schedule'." }
    $kinds = @($Kinds -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })

    Disable-AzContextAutosave -Scope Process | Out-Null
    Connect-AzAccount -Identity | Out-Null

    $failed = 0
    foreach ($r in $mine) {
        if ($kinds.Count -gt 0 -and $kinds -notcontains $r.Type) { continue }
        try {
            if ($KnownTypes -notcontains $r.Type) { $res = New-Result $r 'Skipped' "The runbook does not know the type '$($r.Type)'" '' '' }
            else { $res = Invoke-PlanResource $r }
        }
        catch { $res = New-Result $r 'Failed' $_.Exception.Message '' '' }
        if ($res.Outcome -eq 'Failed') { $failed++ }
        Write-Output ($res | ConvertTo-Json -Compress)
    }
    if ($failed -gt 0) { throw "$failed of $($mine.Count) resources failed. See the result lines above." }
}

Invoke-ScalerJob
