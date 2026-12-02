# Pester 5 tests for runbook/Scale-Resources.ps1.
#   Invoke-Pester automation-template/tests
# They read the functions out of the runbook without running it, and replace every
# call to Azure with a mock, so nothing here touches a live account.

BeforeAll {
    $runbook = Join-Path $PSScriptRoot '..\runbook\Scale-Resources.ps1'
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($runbook, [ref]$null, [ref]$null)
    $functions = $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $false)
    foreach ($f in $functions) { . ([scriptblock]::Create($f.Extent.Text)) }

    # Commands that only exist inside Azure Automation or the Az module.
    function Get-AutomationVariable { param($Name) }
    function Set-AutomationVariable { param($Name, $Value) }
    function Invoke-AzRestMethod { param($Method, $Uri, $Payload) }
    function Disable-AzContextAutosave { param($Scope) }
    function Connect-AzAccount { param([switch]$Identity) }

    $script:ApiVersion = '2023-12-01'
    $script:ArmBase = 'https://management.azure.com'
    $script:KnownTypes = @('AppServicePlan')
    $script:OtherTiers = @('Skip', 'RestoreLater', 'Apply')
    $script:HistoryLimit = 10

    function Get-TestEntry { (ConvertFrom-Json $script:stateJson).'sub-1/my-app-rg/my-app-plan' }

    function New-Plan {
        param($OtherTier = 'Skip', $Sites = @(@{ Name = 'my-app'; AlwaysOn = $true }), $Plan = 'my-app-plan')
        [pscustomobject]@{
            Type = 'AppServicePlan'; Schedule = 'weekday'; OtherTier = $OtherTier
            SubscriptionId = 'sub-1'; ResourceGroup = 'my-app-rg'; Plan = $Plan
            Sites = @($Sites | ForEach-Object { [pscustomobject]$_ })
            Up = [pscustomobject]@{ Sku = 'B1'; Tier = 'Basic'; Instances = 1 }
            Down = [pscustomobject]@{ Sku = 'F1'; Tier = 'Free' }
        }
    }
    function Set-Variable2($config) { $script:variable = ($config | ConvertTo-Json -Depth 8) }
    function New-Config { param($Resources) [pscustomobject]@{ Version = 2; Resources = @($Resources) } }
}

Describe 'Test-ScalerConfig' {
    It 'accepts the example file' {
        $json = Get-Content (Join-Path $PSScriptRoot '..\apps.v2.example.json') -Raw
        @(Test-ScalerConfig (ConvertFrom-Json $json)).Count | Should -Be 0
    }
    It 'refuses the version 1 format with a message that says so' {
        $v1 = ConvertFrom-Json '[{"SubscriptionId":"s","ResourceGroup":"g","Plan":"p","Site":"a"}]'
        $p = @(Test-ScalerConfig $v1)
        $p.Count | Should -Be 1
        $p[0] | Should -Match 'version 1'
    }
    It 'refuses an object without a version as version 1' {
        @(Test-ScalerConfig ([pscustomobject]@{ Resources = @() }))[0] | Should -Match 'version 1'
    }
    It 'refuses a newer version' {
        @(Test-ScalerConfig ([pscustomobject]@{ Version = 3; Resources = @() }))[0] | Should -Match 'version 3'
    }
    It 'refuses an empty list' {
        @(Test-ScalerConfig (New-Config @()))[0] | Should -Match 'no resources'
    }
    It 'refuses an unknown OtherTier' {
        @(Test-ScalerConfig (New-Config (New-Plan -OtherTier 'Maybe')))[0] | Should -Match 'OtherTier'
    }
    It 'refuses the same sku in Up and Down' {
        $r = New-Plan; $r.Down.Sku = 'b1'
        @(Test-ScalerConfig (New-Config $r))[0] | Should -Match 'same Sku'
    }
    It 'refuses a plan listed twice' {
        @(Test-ScalerConfig (New-Config @((New-Plan), (New-Plan))))[0] | Should -Match 'more than once'
    }
    It 'refuses a plan without sites' {
        $r = New-Plan; $r.Sites = @()
        @(Test-ScalerConfig (New-Config $r))[0] | Should -Match 'no Sites'
    }
    It 'refuses instances that are not a whole number of 1 or more' {
        foreach ($bad in 0, -1, 'two') {
            $r = New-Plan; $r.Up.Instances = $bad
            @(Test-ScalerConfig (New-Config $r))[0] | Should -Match 'Instances'
        }
    }
    It 'reports every problem, not only the first' {
        $r = New-Plan -OtherTier 'Maybe'; $r.Up = $null
        @(Test-ScalerConfig (New-Config $r)).Count | Should -Be 2
    }
    It 'lets an unknown type through, to be reported as skipped when it runs' {
        $db = [pscustomobject]@{ Type = 'SqlDatabase'; Schedule = 'weekday' }
        @(Test-ScalerConfig (New-Config $db)).Count | Should -Be 0
    }
}

Describe 'Get-PlanDecision' {
    BeforeAll {
        $script:up = [pscustomobject]@{ Sku = 'B1' }
        $script:down = [pscustomobject]@{ Sku = 'F1' }
    }
    # Direction, tier now, OtherTier, a saved copy exists -> action
    It '<Direction> on <Current> with <Other> (saved <Saved>) is <Action>' -ForEach @(
        @{ Direction = 'Up'; Current = 'B1'; Other = 'Skip'; Saved = $false; Action = 'EnsureAlwaysOn' }
        @{ Direction = 'Up'; Current = 'F1'; Other = 'Skip'; Saved = $false; Action = 'ScaleUp' }
        @{ Direction = 'Up'; Current = 'F1'; Other = 'RestoreLater'; Saved = $false; Action = 'ScaleUp' }
        @{ Direction = 'Up'; Current = 'F1'; Other = 'RestoreLater'; Saved = $true; Action = 'RestoreSaved' }
        @{ Direction = 'Up'; Current = 'F1'; Other = 'Skip'; Saved = $true; Action = 'ScaleUp' }
        @{ Direction = 'Up'; Current = 'P1v3'; Other = 'Skip'; Saved = $false; Action = 'Report' }
        @{ Direction = 'Up'; Current = 'P1v3'; Other = 'RestoreLater'; Saved = $false; Action = 'Report' }
        @{ Direction = 'Up'; Current = 'P1v3'; Other = 'Apply'; Saved = $false; Action = 'ScaleUp' }
        @{ Direction = 'Down'; Current = 'F1'; Other = 'Skip'; Saved = $false; Action = 'Nothing' }
        @{ Direction = 'Down'; Current = 'B1'; Other = 'Skip'; Saved = $false; Action = 'ScaleDown' }
        @{ Direction = 'Down'; Current = 'P1v3'; Other = 'Skip'; Saved = $false; Action = 'Report' }
        @{ Direction = 'Down'; Current = 'P1v3'; Other = 'RestoreLater'; Saved = $false; Action = 'SaveAndScaleDown' }
        @{ Direction = 'Down'; Current = 'P1v3'; Other = 'Apply'; Saved = $false; Action = 'ScaleDown' }
    ) {
        (Get-PlanDecision $Direction $Current $up $down $Other $Saved).Action | Should -Be $Action
    }
    It 'compares sku names without regard to case' {
        (Get-PlanDecision 'Up' 'b1' $up $down 'Skip' $false).Action | Should -Be 'EnsureAlwaysOn'
    }
    It 'treats a missing OtherTier as Skip' {
        (Get-PlanDecision 'Down' 'P1v3' $up $down $null $false).Action | Should -Be 'Report'
    }
}

Describe 'Get-DownBlockers' {
    BeforeAll {
        $script:free = [pscustomobject]@{ Sku = 'F1'; Tier = 'Free' }
        $script:listed = @([pscustomobject]@{ Name = 'my-app' })
        $script:plan = @{ Workers = 1 }
        function New-Info($HostNames = @(@{ Name = 'my-app.azurewebsites.net'; SslState = 'Disabled' }), $SubnetId = $null, $Slots = 0) {
            @{ Name = 'my-app'; HostNames = $HostNames; SubnetId = $SubnetId; SlotCount = $Slots }
        }
    }
    It 'finds nothing on a plain plan' {
        @(Get-DownBlockers $free $listed $plan @('my-app') @(New-Info)).Count | Should -Be 0
    }
    It 'blocks when another app is on the plan' {
        @(Get-DownBlockers $free $listed $plan @('my-app', 'other') @(New-Info))[0] | Should -Match "'other'"
    }
    It 'matches site names without regard to case' {
        @(Get-DownBlockers $free $listed $plan @('MY-APP') @(New-Info)).Count | Should -Be 0
    }
    It 'blocks more than one instance' {
        @(Get-DownBlockers $free $listed @{ Workers = 2 } @('my-app') @(New-Info))[0] | Should -Match '2 instances'
    }
    It 'blocks a deployment slot' {
        @(Get-DownBlockers $free $listed $plan @('my-app') @(New-Info -Slots 1))[0] | Should -Match 'slot'
    }
    It 'blocks virtual network integration' {
        @(Get-DownBlockers $free $listed $plan @('my-app') @(New-Info -SubnetId '/subnets/x'))[0] | Should -Match 'virtual network'
    }
    It 'blocks a custom domain on Free, bound or not' {
        $h = @(@{ Name = 'my-app.azurewebsites.net'; SslState = 'Disabled' }, @{ Name = 'www.example.com'; SslState = 'Disabled' })
        @(Get-DownBlockers $free $listed $plan @('my-app') @(New-Info -HostNames $h))[0] | Should -Match 'custom domain'
    }
    It 'lets a custom domain without TLS through on Shared, and blocks one with it' {
        $shared = [pscustomobject]@{ Sku = 'D1'; Tier = 'Shared' }
        $plain = @(@{ Name = 'www.example.com'; SslState = 'Disabled' })
        $bound = @(@{ Name = 'www.example.com'; SslState = 'SniEnabled' })
        @(Get-DownBlockers $shared $listed $plan @('my-app') @(New-Info -HostNames $plain)).Count | Should -Be 0
        @(Get-DownBlockers $shared $listed $plan @('my-app') @(New-Info -HostNames $bound))[0] | Should -Match 'TLS'
    }
    It 'ignores the default and Kudu host names' {
        $h = @(@{ Name = 'my-app.azurewebsites.net'; SslState = 'Disabled' }, @{ Name = 'my-app.scm.azurewebsites.net'; SslState = 'Disabled' })
        @(Get-DownBlockers $free $listed $plan @('my-app') @(New-Info -HostNames $h)).Count | Should -Be 0
    }
    It 'checks only the app list when the Down tier is not Free or Shared' {
        $basic = [pscustomobject]@{ Sku = 'B1'; Tier = 'Basic' }
        @(Get-DownBlockers $basic $listed @{ Workers = 3 } @('my-app') @(New-Info -Slots 2)).Count | Should -Be 0
        @(Get-DownBlockers $basic $listed @{ Workers = 3 } @('my-app', 'other') @(New-Info)).Count | Should -Be 1
    }
}

Describe 'The saved state' {
    It 'keeps the last 10 snapshots, oldest dropped' {
        $state = [pscustomobject]@{}
        1..13 | ForEach-Object { Add-StateHistory $state 'k' ([pscustomobject]@{ N = $_ }) }
        $h = @((Get-StateEntry $state 'k').History)
        $h.Count | Should -Be 10
        $h[0].N | Should -Be 4
        $h[-1].N | Should -Be 13
    }
    It 'keeps each plan apart' {
        $state = [pscustomobject]@{}
        Add-StateHistory $state 'a' ([pscustomobject]@{ N = 1 })
        Add-StateHistory $state 'b' ([pscustomobject]@{ N = 2 })
        @((Get-StateEntry $state 'a').History).Count | Should -Be 1
    }
    It 'does not overwrite a copy that was never restored' {
        $state = [pscustomobject]@{}
        Set-StateRestore $state 'k' ([pscustomobject]@{ Sku = 'P1v3' }) | Should -BeTrue
        Set-StateRestore $state 'k' ([pscustomobject]@{ Sku = 'B2' }) | Should -BeFalse
        (Get-StateEntry $state 'k').Restore.Sku | Should -Be 'P1v3'
        Clear-StateRestore $state 'k'
        Set-StateRestore $state 'k' ([pscustomobject]@{ Sku = 'B2' }) | Should -BeTrue
    }
    It 'survives being written as JSON and read back' {
        $state = [pscustomobject]@{}
        Add-StateHistory $state 'k' ([pscustomobject]@{ N = 1 })
        Set-StateRestore $state 'k' ([pscustomobject]@{ Sku = 'P1v3' }) | Out-Null
        $back = ConvertFrom-Json ($state | ConvertTo-Json -Depth 8 -Compress)
        @($back.k.History).Count | Should -Be 1
        $back.k.Restore.Sku | Should -Be 'P1v3'
    }
}

Describe 'Scaling one plan' {
    BeforeEach {
        $Direction = 'Down'; $Schedule = 'weekday'
        $script:calls = New-Object System.Collections.Generic.List[string]
        $script:alwaysOn = @{ 'my-app' = $true }
        $script:sku = 'B1'
        Mock Start-Sleep {}
        Mock Get-PlanState { @{ Sku = $script:sku; Tier = 'Basic'; Workers = 1 } }
        Mock Get-PlanSiteNames { @('my-app') }
        Mock Get-SiteInfo { @{ Name = $site; HostNames = @(); SubnetId = $null; SlotCount = 0 } }
        Mock Get-AlwaysOn { $script:alwaysOn[$site] }
        Mock Set-AlwaysOn { $script:calls.Add("AlwaysOn $site=$value"); $script:alwaysOn[$site] = $value }
        Mock Set-PlanSku { $script:calls.Add("Sku $sku/$instances"); $script:sku = $sku }
        $script:stateJson = '{}'
        $script:writes = 0
        Mock Get-AutomationVariable { $script:stateJson }
        Mock Set-AutomationVariable { $script:writes++; $script:stateJson = $Value }
    }

    It 'scales down: Always On off first, then the tier' {
        $res = Invoke-PlanResource (New-Plan)
        $res.Outcome | Should -Be 'Changed'
        $script:calls | Should -Be @('AlwaysOn my-app=False', 'Sku F1/')
        $res.Before | Should -Be 'B1 x1'
        $res.After | Should -Be 'F1 x1'
    }
    It 'puts Always On back and reports a failure when the tier change is refused' {
        Mock Set-PlanSku { throw 'Quota exceeded' }
        $res = Invoke-PlanResource (New-Plan)
        $res.Outcome | Should -Be 'Failed'
        $res.Reason | Should -Match 'Quota exceeded'
        $script:alwaysOn['my-app'] | Should -BeTrue
        $script:calls | Should -Be @('AlwaysOn my-app=False', 'AlwaysOn my-app=True')
    }
    It 'turns back on only what it turned off' {
        $script:alwaysOn['quiet'] = $false
        Mock Set-PlanSku { throw 'refused' }
        Invoke-PlanResource (New-Plan -Sites @(@{ Name = 'my-app'; AlwaysOn = $true }, @{ Name = 'quiet'; AlwaysOn = $true })) | Out-Null
        $script:calls | Should -Not -Contain 'AlwaysOn quiet=True'
    }
    It 'leaves a site whose AlwaysOn is false alone' {
        Invoke-PlanResource (New-Plan -Sites @(@{ Name = 'my-app'; AlwaysOn = $false })) | Out-Null
        $script:calls | Should -Be @('Sku F1/')
    }
    It 'changes nothing, and says why, when something blocks the Free tier' {
        Mock Get-PlanSiteNames { @('my-app', 'other') }
        $res = Invoke-PlanResource (New-Plan)
        $res.Outcome | Should -Be 'Skipped'
        $res.Reason | Should -Match 'Blocked'
        $script:calls.Count | Should -Be 0
    }
    It 'does nothing when the plan is already down' {
        $script:sku = 'F1'
        $res = Invoke-PlanResource (New-Plan)
        $res.Outcome | Should -Be 'Unchanged'
        $script:calls.Count | Should -Be 0
    }
    It 'reports a plan on another tier and changes nothing under Skip' {
        $script:sku = 'P1v3'
        $res = Invoke-PlanResource (New-Plan)
        $res.Outcome | Should -Be 'Skipped'
        $script:calls.Count | Should -Be 0
    }
    It 'scales a plan on another tier down under Apply' {
        $script:sku = 'P1v3'
        (Invoke-PlanResource (New-Plan -OtherTier 'Apply')).Outcome | Should -Be 'Changed'
        $script:calls | Should -Contain 'Sku F1/'
    }
    It 'saves the other tier, then restores it at scale up (RestoreLater)' {
        $script:sku = 'P1v3'
        Mock Get-PlanState { @{ Sku = $script:sku; Tier = 'PremiumV3'; Workers = 1 } }
        Invoke-PlanResource (New-Plan -OtherTier 'RestoreLater') | Out-Null
        (Get-TestEntry).Restore.Sku | Should -Be 'P1v3'
        (Get-TestEntry).Restore.Instances | Should -Be 1

        # The saved copy had two instances; scale up restores both.
        $script:stateJson = $script:stateJson -replace '"Instances":1,"SavedAt"', '"Instances":2,"SavedAt"'
        $script:calls.Clear()
        $Direction = 'Up'
        $res = Invoke-PlanResource (New-Plan -OtherTier 'RestoreLater')
        $res.Outcome | Should -Be 'Changed'
        $script:calls | Should -Contain 'Sku P1v3/2'
        (Get-TestEntry).Restore | Should -BeNullOrEmpty
    }
    It 'blocks the Free tier for a plan that has more than one instance, and saves nothing' {
        $script:sku = 'P1v3'
        Mock Get-PlanState { @{ Sku = $script:sku; Tier = 'PremiumV3'; Workers = 2 } }
        $res = Invoke-PlanResource (New-Plan -OtherTier 'RestoreLater')
        $res.Outcome | Should -Be 'Skipped'
        $res.Reason | Should -Match '2 instances'
        $script:writes | Should -Be 0
    }
    It 'does not save a copy when the scale down is blocked' {
        $script:sku = 'P1v3'
        Mock Get-PlanSiteNames { @('my-app', 'other') }
        Invoke-PlanResource (New-Plan -OtherTier 'RestoreLater') | Out-Null
        $script:writes | Should -Be 0
    }
    It 'keeps the copy saved earlier instead of overwriting it' {
        $script:stateJson = '{"sub-1/my-app-rg/my-app-plan":{"Restore":{"Sku":"P2v3","Tier":"PremiumV3","Instances":1,"SavedAt":"2026-12-01"},"History":[]}}'
        $script:sku = 'B2'
        $res = Invoke-PlanResource (New-Plan -OtherTier 'RestoreLater')
        $res.Outcome | Should -Be 'Changed'
        $res.Reason | Should -Match 'Kept the copy saved earlier'
        (Get-TestEntry).Restore.Sku | Should -Be 'P2v3'
        @((Get-TestEntry).History)[-1].Sku | Should -Be 'B2'
    }
    It 'saves the settings before every change' {
        Invoke-PlanResource (New-Plan) | Out-Null
        $h = @((Get-TestEntry).History)
        $h.Count | Should -Be 1
        $h[0].Sku | Should -Be 'B1'
        $h[0].Direction | Should -Be 'Down'
        $h[0].Sites[0].Name | Should -Be 'my-app'
        $h[0].Sites[0].AlwaysOn | Should -BeTrue
    }
    It 'saves nothing when nothing changes' {
        $script:sku = 'F1'
        Invoke-PlanResource (New-Plan) | Out-Null
        $script:writes | Should -Be 0
    }
    It 'changes nothing when the settings cannot be saved' {
        Mock Set-AutomationVariable { throw 'variable locked' }
        $res = Invoke-PlanResource (New-Plan)
        $res.Outcome | Should -Be 'Failed'
        $res.Reason | Should -Match 'Nothing was changed'
        $script:calls.Count | Should -Be 0
    }
    It 'changes nothing when the ScalerState variable is missing' {
        $script:stateJson = $null
        $Direction = 'Up'; $script:sku = 'F1'
        $res = Invoke-PlanResource (New-Plan)
        $res.Outcome | Should -Be 'Failed'
        $res.Reason | Should -Match 'ScalerState'
        $script:calls.Count | Should -Be 0
    }
    It 'reports a failure when the copy to restore cannot be saved after the change' {
        $script:sku = 'P1v3'
        $script:fail = $false
        Mock Set-AutomationVariable { if ($script:fail) { throw 'locked' } else { $script:stateJson = $Value } }
        Mock Set-PlanSku { $script:sku = $sku; $script:fail = $true }
        $res = Invoke-PlanResource (New-Plan -OtherTier 'RestoreLater')
        $res.Outcome | Should -Be 'Failed'
        $res.Reason | Should -Match 'copy to restore'
    }

    It 'scales up with the instance count, then turns Always On on' {
        $Direction = 'Up'; $script:sku = 'F1'; $script:alwaysOn['my-app'] = $false
        $r = New-Plan; $r.Up.Instances = 2
        $res = Invoke-PlanResource $r
        $res.Outcome | Should -Be 'Changed'
        $script:calls | Should -Be @('Sku B1/2', 'AlwaysOn my-app=True')
    }
    It 'leaves the instance count alone when Up has none' {
        $Direction = 'Up'; $script:sku = 'F1'
        $r = New-Plan; $r.Up.PSObject.Properties.Remove('Instances')
        Invoke-PlanResource $r | Out-Null
        $script:calls[0] | Should -Be 'Sku B1/'
    }
    It 'reports Failed when Always On is refused after the tier changed' {
        $Direction = 'Up'; $script:sku = 'F1'; $script:alwaysOn['my-app'] = $false
        Mock Set-AlwaysOn { throw 'not accepted' }
        $res = Invoke-PlanResource (New-Plan)
        $res.Outcome | Should -Be 'Failed'
        $res.Reason | Should -Match 'tier changed'
    }
    It 'makes sure Always On is on when the plan is already up' {
        $Direction = 'Up'; $script:alwaysOn['my-app'] = $false
        $res = Invoke-PlanResource (New-Plan)
        $res.Outcome | Should -Be 'Unchanged'
        $script:calls | Should -Be @('AlwaysOn my-app=True')
    }
    It 'leaves Always On alone on an already-up plan when it is already on' {
        $Direction = 'Up'
        Invoke-PlanResource (New-Plan) | Out-Null
        $script:calls.Count | Should -Be 0
    }
}

Describe 'Invoke-ScalerJob' {
    BeforeEach {
        $Direction = 'Down'; $Schedule = 'weekday'; $Kinds = ''
        $script:connected = $false
        Mock Connect-AzAccount { $script:connected = $true }
        Mock Disable-AzContextAutosave {}
        $script:variable = $null
        Mock Get-AutomationVariable { $script:variable }
        $script:run = New-Object System.Collections.Generic.List[string]
        Mock Invoke-PlanResource { $script:run.Add($r.Plan); New-Result $r 'Changed' '' 'B1 x1' 'F1 x1' }
    }
    It 'stops before signing in or changing anything when the variable is version 1' {
        $script:variable = '[{"SubscriptionId":"s","ResourceGroup":"g","Plan":"p","Site":"a"}]'
        { Invoke-ScalerJob } | Should -Throw '*version 1*'
        $script:connected | Should -BeFalse
        $script:run.Count | Should -Be 0
    }
    It 'stops when the variable is missing, or not JSON' {
        $script:variable = $null
        { Invoke-ScalerJob } | Should -Throw '*empty or missing*'
        $script:variable = '{ nope'
        { Invoke-ScalerJob } | Should -Throw '*not valid JSON*'
    }
    It 'stops when no resource has the schedule' {
        Set-Variable2 (New-Config (New-Plan))
        $Schedule = 'weekend'
        { Invoke-ScalerJob } | Should -Throw '*weekend*'
    }
    It 'acts only on the resources of its schedule and prints one JSON line each' {
        $other = New-Plan -Plan 'other-plan'; $other.Schedule = 'weekend'
        Set-Variable2 (New-Config @((New-Plan), (New-Plan -Plan 'second-plan'), $other))
        $lines = @(Invoke-ScalerJob)
        $script:run | Should -Be @('my-app-plan', 'second-plan')
        $lines.Count | Should -Be 2
        ($lines[0] | ConvertFrom-Json).Outcome | Should -Be 'Changed'
        ($lines[0] | ConvertFrom-Json).Schedule | Should -Be 'weekday'
    }
    It 'reports a type it does not know as skipped' {
        $db = [pscustomobject]@{ Type = 'SqlDatabase'; Schedule = 'weekday'; SubscriptionId = 's'; Plan = 'db' }
        Set-Variable2 (New-Config @($db))
        $line = (@(Invoke-ScalerJob))[0] | ConvertFrom-Json
        $line.Outcome | Should -Be 'Skipped'
        $line.Reason | Should -Match 'SqlDatabase'
    }
    It 'acts only on the kinds it is given' {
        $db = [pscustomobject]@{ Type = 'SqlDatabase'; Schedule = 'weekday' }
        Set-Variable2 (New-Config @((New-Plan), $db))
        $Kinds = 'AppServicePlan'
        @(Invoke-ScalerJob).Count | Should -Be 1
        $Kinds = 'SqlDatabase'
        @(Invoke-ScalerJob).Count | Should -Be 1
    }
    It 'tries every resource, then fails the job if one failed' {
        Set-Variable2 (New-Config @((New-Plan), (New-Plan -Plan 'second-plan'), (New-Plan -Plan 'third-plan')))
        Mock Invoke-PlanResource {
            $script:run.Add($r.Plan)
            if ($r.Plan -eq 'my-app-plan') { throw 'boom' }
            New-Result $r 'Changed' '' '' ''
        }
        $out = @()
        { $script:out = @(Invoke-ScalerJob) } | Should -Throw '*1 of 3*'
        $script:run | Should -Be @('my-app-plan', 'second-plan', 'third-plan')
    }
}
