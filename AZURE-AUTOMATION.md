# Set up the scaler with Azure Automation

An **Azure Automation Account** runs a PowerShell runbook on two schedules: one
scales the App Service plan up and turns Always On on, the other turns it off and
scales down. The runbook signs in with a **managed identity**, so there is no
secret to store or renew.

> **Automating this:** the steps below are the manual, one-app walkthrough. To
> deploy the same setup from parameters (and repeat it for other projects), use
> [`automation-template/`](automation-template/README.md) — a `deploy.ps1` and a
> Bicep template that provision everything here in one command.

---

## Prerequisites

- Permission to create resources in subscription `<subscription-id>`
  and to assign roles (`User Access Administrator` or `Owner`) on the plan and app.
- The app service plan `my-app-plan` and app `my-app` in resource
  group `my-app-rg`.

All steps are shown for the **Portal** with an **Azure CLI** equivalent.

---

## Step 1 — Create the Automation Account with a managed identity

**Portal:** Create a resource → *Automation Account*.
- Resource group: `my-app-rg` (or any RG in the same subscription).
- Name: `my-automation`.
- Region: `East US` (the app service plan is in `mexicocentral`; the two regions
  do not need to match).
- **Advanced tab → Managed identities → enable *System assigned*.**
- Create.

**CLI:**
```bash
az automation account create \
  --resource-group my-app-rg \
  --name my-automation \
  --location eastus \
  --assign-identity '[system]'
```

Note the printed managed-identity **principalId** (also visible under
*Account Settings → Identity → System assigned → Object (principal) ID*).

---

## Step 2 — Grant the managed identity the same two roles

Least-privilege (recommended), scoped to the exact resources:

| Scope | Role |
|---|---|
| App Service Plan `my-app-plan` | `Web Plan Contributor` |
| App Service `my-app` | `Website Contributor` |

**Portal:** open the **plan** → *Access control (IAM)* → *Add role assignment*
→ role `Web Plan Contributor` → *Assign access to* **Managed identity** →
select `my-automation`. Repeat on the **app** `my-app` with
`Website Contributor`.

**CLI** (replace `<MI_PRINCIPAL_ID>` with the principalId from Step 1):
```bash
SUB='<subscription-id>'

az role assignment create \
  --assignee-object-id <MI_PRINCIPAL_ID> --assignee-principal-type ServicePrincipal \
  --role "Web Plan Contributor" \
  --scope "/subscriptions/$SUB/resourceGroups/my-app-rg/providers/Microsoft.Web/serverfarms/my-app-plan"

az role assignment create \
  --assignee-object-id <MI_PRINCIPAL_ID> --assignee-principal-type ServicePrincipal \
  --role "Website Contributor" \
  --scope "/subscriptions/$SUB/resourceGroups/my-app-rg/providers/Microsoft.Web/sites/my-app"
```

> Simpler but broader: a single `Contributor` on resource group `my-app-rg`.

Role assignments can take a few minutes to propagate before the first run works.

---

## Step 3 — Create the runbook

**Portal:** Automation Account → *Process Automation → Runbooks* →
*Create a runbook*.
- Name: `Scale-AppServicePlan`
- Type: **PowerShell**
- Runtime version: **7.6**. 7.2 is retired; a newer runtime may need a runtime
  environment, which the portal offers when you create the runbook
- Create.

Paste the script below into the editor, then **Save** and **Publish**.

It uses `Invoke-AzRestMethod` (part of `Az.Accounts`, always available — no
extra module imports needed).
It is **config-driven**: add more apps by adding objects to `$Apps`, or move
that list into an Automation Variable (see Step 6, optional).

```powershell
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Up', 'Down')]
    [string] $Direction
)

$ErrorActionPreference = 'Stop'
$ApiVersion = '2023-12-01'
$ArmBase    = 'https://management.azure.com'

# One object per app. Add more lines for additional apps.
$Apps = @(
    [pscustomobject]@{
        SubscriptionId = '<subscription-id>'
        ResourceGroup  = 'my-app-rg'
        Plan           = 'my-app-plan'
        Site           = 'my-app'
    }
)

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

$errors = @()
foreach ($a in $Apps) {
    try {
        if ($Direction -eq 'Up') {
            Set-Sku $a.SubscriptionId $a.ResourceGroup $a.Plan 'B1' 'Basic'
            # Wait for the plan to finish provisioning Basic before Always On.
            for ($i = 0; $i -lt 6 -and (Get-PlanSku $a.SubscriptionId $a.ResourceGroup $a.Plan) -ne 'B1'; $i++) {
                Start-Sleep -Seconds 10
            }
            Set-AlwaysOn $a.SubscriptionId $a.ResourceGroup $a.Site $true
            Write-Output "$($a.Site): OK -> Basic B1, Always On = on"
        }
        else {
            # Disable Always On first (F1 forces it off anyway).
            try { Set-AlwaysOn $a.SubscriptionId $a.ResourceGroup $a.Site $false } catch { }
            Set-Sku $a.SubscriptionId $a.ResourceGroup $a.Plan 'F1' 'Free'
            Write-Output "$($a.Site): OK -> Free F1, Always On = off"
        }
    }
    catch {
        $msg = "$($a.Site): FAILED ($Direction) - $_"
        Write-Error $msg
        $errors += $msg
    }
}

if ($errors.Count -gt 0) { throw ($errors -join "`n") }
```

---

## Step 4 — (Notifications) Get an email when it runs

Two options — pick one:

**A. Alert on job status (recommended, zero runbook code).**
1. Create an **Action Group** (Monitor → Alerts → Action groups) with an
   *Email* action to `you@example.com`.
2. Automation Account → *Alerts* → *Create alert rule* → signal
   **Total Jobs**, filter Runbook = `Scale-AppServicePlan`, Status =
   `Failed` (and optionally a second rule for `Completed`) → use the Action
   Group. A `throw` in the runbook marks the job *Failed*, so failures always
   notify; success notifications are optional.

**B. Email from inside the runbook.** Add a call to an email service at the end of
the script. Option A is simpler to set up.

---

## Step 5 — Create the two schedules

**Portal:** Automation Account → *Shared Resources → Schedules* → *Add a schedule*.

Create two recurring schedules. **Set the Time zone explicitly** to
`America/Mexico_City` (the portal lists it by its UTC-06:00 Mexico City entry)
so the hours are local:

| Schedule name | Recurrence | Time |
|---|---|---|
| `weekday-up` | Recur every 1 week on Mon, Tue, Wed, Thu, Fri | 07:00 |
| `weekday-down` | Recur every 1 week on Mon, Tue, Wed, Thu, Fri | 21:00 |

Then link each to the runbook: Runbook `Scale-AppServicePlan` → *Schedules* →
*Add a schedule*:
- Link `weekday-up` → parameter **Direction = `Up`**
- Link `weekday-down` → parameter **Direction = `Down`**

No weekend schedules are needed: Friday 21:00 → F1 holds Free all weekend;
Monday 07:00 → B1 restores it.

---

## Step 6 — (Optional) Move the app list to an Automation Variable

If you would rather edit config than the runbook when adding apps:
1. *Shared Resources → Variables* → create `ScalerApps` (String), value =
   a JSON array, e.g.
   `[{"SubscriptionId":"<subscription-id>","ResourceGroup":"my-app-rg","Plan":"my-app-plan","Site":"my-app"}]`
2. Replace the `$Apps = @(...)` block in the runbook with:
   ```powershell
   $Apps = (Get-AutomationVariable -Name 'ScalerApps') | ConvertFrom-Json
   ```

---

## Step 7 — Test and verify

1. Runbook → *Start* → Direction `Down`. Wait for *Completed*. In the Portal
   confirm the plan = **Free F1** and `my-app` Always On = **Off**.
2. Runbook → *Start* → Direction `Up`. Confirm plan = **Basic B1** and Always
   On = **On**.
3. If a run is **Failed** with a 403 on the Always On call, the managed identity
   is missing `Website Contributor` on the app — re-check Step 2 and allow a few
   minutes for propagation.
4. Confirm the schedules show a correct *Next run* time in your local zone.
5. Confirm the alert/email fires (Step 4).

---

## Notes & limits

- **Free grant:** 500 job-minutes/month included; these runbooks finish in
  seconds, so cost stays €0.
- **Always On** can only be set on Basic+ — that is why Up sets the SKU first
  and Down disables Always On first.
- **Module:** the script intentionally uses only `Invoke-AzRestMethod`
  (`Az.Accounts`), which is preinstalled — no module imports or version pinning
  needed. If you later switch to `Set-AzAppServicePlan` / `Set-AzWebApp`,
  import `Az.Websites` into the Automation Account first.
- **Runtime:** PowerShell 7.2 was retired by Azure Automation on 30 September
  2026: runbooks on it still run but get no security updates. Use PowerShell 7.6
  for new runbooks (see `ui-draft/DESIGN.md`, Runbook runtime). The script also
  works on 5.1.
