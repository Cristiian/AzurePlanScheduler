param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Up', 'Down')]
    [string] $Direction
)

# Generic App Service Plan scaler runbook.
# App list comes from the Automation Variable 'ScalerApps' (a JSON array), so the
# same runbook serves any project without code edits. Each element:
#   {
#     "SubscriptionId": "...",         (required)
#     "ResourceGroup":  "...",         (required)
#     "Plan":           "...",         (required) App Service Plan name
#     "Site":           "...",         (required) App Service (web app) name
#     "UpSku":   "B1",   "UpTier":   "Basic",   (optional, defaults shown)
#     "DownSku": "F1",   "DownTier": "Free",     (optional, defaults shown)
#     "AlwaysOn": true                            (optional, default true)
#   }

$ErrorActionPreference = 'Stop'
$ApiVersion = '2023-12-01'
$ArmBase    = 'https://management.azure.com'

$Apps = (Get-AutomationVariable -Name 'ScalerApps') | ConvertFrom-Json
if (-not $Apps) { throw "Automation Variable 'ScalerApps' is empty or missing." }

# Authenticate as the Automation account's system-assigned managed identity.
Disable-AzContextAutosave -Scope Process | Out-Null
Connect-AzAccount -Identity | Out-Null

# NOTE: We use Invoke-AzRestMethod with -Uri (absolute URL), NOT -Path. Some
# Az.Accounts versions URL-encode the '?' in -Path, which strips api-version
# and yields a "MissingApiVersionParameter" 400.

function Set-Sku($sub, $rg, $plan, $name, $tier) {
    $uri  = "$ArmBase/subscriptions/$sub/resourceGroups/$rg/providers/Microsoft.Web/serverfarms/$plan" +
            "?api-version=$ApiVersion"
    $body = @{ sku = @{ name = $name; tier = $tier } } | ConvertTo-Json -Depth 5
    $r    = Invoke-AzRestMethod -Method PATCH -Uri $uri -Payload $body
    if ($r.StatusCode -ge 300) { throw "SKU $name failed ($($r.StatusCode)): $($r.Content)" }
}

function Set-AlwaysOn($sub, $rg, $site, $value) {
    $uri  = "$ArmBase/subscriptions/$sub/resourceGroups/$rg/providers/Microsoft.Web/sites/$site/config/web" +
            "?api-version=$ApiVersion"
    $body = @{ properties = @{ alwaysOn = $value } } | ConvertTo-Json -Depth 5
    $r    = Invoke-AzRestMethod -Method PATCH -Uri $uri -Payload $body
    if ($r.StatusCode -ge 300) { throw "AlwaysOn=$value failed ($($r.StatusCode)): $($r.Content)" }
}

function Get-PlanSku($sub, $rg, $plan) {
    $uri = "$ArmBase/subscriptions/$sub/resourceGroups/$rg/providers/Microsoft.Web/serverfarms/$plan" +
           "?api-version=$ApiVersion"
    (Invoke-AzRestMethod -Method GET -Uri $uri).Content | ConvertFrom-Json |
        Select-Object -ExpandProperty sku | Select-Object -ExpandProperty name
}

# ?? (null-coalescing) is PS7-only; use an explicit helper so the runbook also
# works on the 5.1 runtime.
function Coalesce($value, $default) {
    if ($null -eq $value -or $value -eq '') { return $default }
    return $value
}

$errors = @()
foreach ($a in $Apps) {
    $upSku   = Coalesce $a.UpSku   'B1'
    $upTier  = Coalesce $a.UpTier  'Basic'
    $downSku = Coalesce $a.DownSku 'F1'
    $downTier = Coalesce $a.DownTier 'Free'
    $wantAlwaysOn = if ($null -ne $a.AlwaysOn) { [bool]$a.AlwaysOn } else { $true }

    try {
        if ($Direction -eq 'Up') {
            Set-Sku $a.SubscriptionId $a.ResourceGroup $a.Plan $upSku $upTier
            if ($wantAlwaysOn) {
                # Wait for the plan to finish provisioning the paid tier before
                # Always On is accepted.
                for ($i = 0; $i -lt 6 -and (Get-PlanSku $a.SubscriptionId $a.ResourceGroup $a.Plan) -ne $upSku; $i++) {
                    Start-Sleep -Seconds 10
                }
                Set-AlwaysOn $a.SubscriptionId $a.ResourceGroup $a.Site $true
                Write-Output "$($a.Site): OK -> $upSku $upTier, Always On = on"
            }
            else {
                Write-Output "$($a.Site): OK -> $upSku $upTier (Always On not managed)"
            }
        }
        else {
            # Disable Always On first (Free tier forces it off anyway; harmless
            # if the target tier still supports it).
            if ($wantAlwaysOn) {
                try { Set-AlwaysOn $a.SubscriptionId $a.ResourceGroup $a.Site $false } catch { }
            }
            Set-Sku $a.SubscriptionId $a.ResourceGroup $a.Plan $downSku $downTier
            Write-Output "$($a.Site): OK -> $downSku $downTier, Always On = off"
        }
    }
    catch {
        $msg = "$($a.Site): FAILED ($Direction) - $_"
        Write-Error $msg
        $errors += $msg
    }
}

if ($errors.Count -gt 0) { throw ($errors -join "`n") }
