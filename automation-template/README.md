# automation-template — reusable Azure App Service scaler

Stamp out the whole Azure Automation-based B1⇄F1 + Always On scaler for any
project from parameters, instead of clicking through the portal (the manual
procedure in [../AZURE-AUTOMATION.md](../AZURE-AUTOMATION.md)).

Two interchangeable delivery paths deploy the **same** resources:

- **`deploy.ps1`** — parameterized, idempotent Az PowerShell. **Recommended** and
  fully self-contained (imports the runbook from a local file, links schedules
  with parameters, handles cross-RG/cross-subscription apps).
- **`bicep/main.bicep`** — declarative IaC alternative, with two caveats (below).

Both create: an Automation Account with a **system-assigned managed identity**,
the `ScalerApps` variable, the generic runbook, `weekday-up`/`weekday-down`
schedules linked with `Direction`, the two role assignments per app, and a
**failure-email** Action Group + alert.

## Files

| File | Purpose |
|---|---|
| `runbook/Scale-AppServicePlan.ps1` | Generic runbook. Reads its app list from the `ScalerApps` Automation Variable — no per-project code edits. |
| `deploy.ps1` | Primary deployment script (needs the Az PowerShell module). |
| `deploy-rest.ps1` | Same deployment through the Azure CLI and REST, no Az module. Previews unless `-Apply`; add `-WithSchedules` after a manual test. `Get-Help .\deploy-rest.ps1 -Examples` shows usage. |
| `runbook/Scale-Resources.ps1` | **Runbook version 2** (draft, not deployed). Reads the version 2 `ScalerApps` format (`apps.v2.example.json`), takes `Direction` and `Schedule`, and prints one JSON result line per resource. Tests: `tests/Scale-Resources.Tests.ps1`, run with `Invoke-Pester automation-template/tests` (Pester 5). `deploy-rest.ps1` deploys it when the apps file is `"Version": 2` (runtime environment, `ScalerState`, schedules with `Schedule`) and version 1 otherwise |
| `test-runtime.ps1`, `runbook/Test-Runtime.ps1` | Tries a PowerShell 7.x runtime on a **test** subscription: an Automation account, a runtime environment and one probe job. Previews unless `-Apply`; `-Remove -Apply` deletes the account. It grants no roles and touches no app. |
| `apps.example.json` | Example app list (becomes `ScalerApps`). Copy it to `apps.<name>.local.json`, which is not committed. |
| `bicep/main.bicep` | Declarative alternative. |
| `bicep/main.parameters.example.json` | Example Bicep params. |

## App config schema (`apps.*.json` / `ScalerApps`)

A JSON array, one object per app. Only the first four fields are required:

```json
[
  {
    "SubscriptionId": "<subscription-id>",
    "ResourceGroup": "my-app-rg",
    "Plan": "my-app-plan",
    "Site": "my-app",
    "UpSku": "B1",   "UpTier": "Basic",
    "DownSku": "F1", "DownTier": "Free",
    "AlwaysOn": true
  }
]
```

Defaults when the optional fields are omitted: `UpSku=B1/UpTier=Basic`,
`DownSku=F1/DownTier=Free`, `AlwaysOn=true`. Add more objects for more apps —
even in different resource groups or subscriptions (via `deploy.ps1`).

---

## Path A — `deploy.ps1` (recommended)

Prereqs: the **Az** module (`Az.Accounts`, `Az.Automation`, `Az.Resources`,
`Az.Monitor`) and an authenticated context. You need permission to create the
Automation Account **and** to assign roles on the target plan/app
(`User Access Administrator` or `Owner` on those resources).

```powershell
Connect-AzAccount    # once per session (or pass -Login)

./deploy.ps1 `
    -SubscriptionId <subscription-id> `
    -ResourceGroup  my-app-rg `
    -AutomationAccountName my-automation `
    -AppsConfigPath ./apps.example.json `
    -NotifyEmail you@example.com
```

Optional parameters (defaults match the example schedule):
`-Location eastus`, `-UpTime 07:00`, `-DownTime 21:00`,
`-TimeZone 'America/Mexico_City'`,
`-WeekDays Monday,Tuesday,Wednesday,Thursday,Friday`,
`-RunbookName`, `-RunbookPath`, `-ActionGroupName`, `-ActionGroupShort`.

The script is **idempotent** — re-run it any time to converge (adopts an existing
account, skips already-present roles, refreshes the runbook/variable, recreates
the schedules). Re-running it against `my-automation` will not change the app's
current tier; it only (re)provisions the automation. It does replace that
account's runbook with the generic one, and adds the `scaler-alerts` action group
and `my-automation-failed` alert next to the existing `my-alerts` and
`info`, so a failed job can notify twice.

For a new project: copy `apps.example.json`, edit the values, and run with new
`-ResourceGroup` / `-AutomationAccountName` / `-AppsConfigPath` / `-NotifyEmail`.

---

## Path B — Bicep

```powershell
# 1. Host the runbook where Azure can fetch it (publishContentLink cannot inline).
#    e.g. commit this repo and use the raw GitHub URL, or upload the .ps1 to a
#    storage blob and use its (SAS) URL. Put that URL in runbookContentUri.

# 2. Copy and edit the params.
cp bicep/main.parameters.example.json bicep/main.parameters.json

# 3. Validate and deploy into the resource group that holds the plan + app.
az bicep build -f bicep/main.bicep          # compile check
az deployment group what-if `
    -g my-app-rg -f bicep/main.bicep -p @bicep/main.parameters.json
az deployment group create `
    -g my-app-rg -f bicep/main.bicep -p @bicep/main.parameters.json
```

### Bicep caveats

1. **Runbook content cannot be inlined.** `publishContentLink.uri` must point at a
   reachable URL for `Scale-AppServicePlan.ps1` (GitHub raw, or a storage blob
   SAS). `deploy.ps1` has no such requirement — it imports the local file.
2. **Role assignments assume same-RG.** `main.bicep` assigns the two roles on the
   plan and app as `existing` resources **in the deployment's resource group**. If
   an app's plan/site live in another RG or subscription, use `deploy.ps1` or
   convert the role assignments to modules scoped elsewhere.
3. **`ScalerApps` variable encoding.** Automation string variables are stored
   JSON-encoded; the template wraps/escapes `scalerAppsJson` accordingly. If the
   runbook ever reports the variable is empty/invalid, set it once with
   `deploy.ps1` (or `Set-AzAutomationVariable`), which encodes it correctly.

---

## Verification

1. **Compile/parse** (no Azure needed):
   - `az bicep build -f bicep/main.bicep` → no errors.
   - `deploy.ps1` and the runbook parse (already verified with the PowerShell AST
     parser).
2. **Idempotent redeploy over the live setup** (safest end-to-end): run `deploy.ps1`
   with your current values. It should converge `my-automation` with no
   errors and without changing the app's tier. Confirm in the portal that the
   runbook, `ScalerApps` variable, both schedules, and the `*-failed` alert exist.
3. **Runbook works from the variable:** Start the runbook `Direction=Down` then
   `Direction=Up`; confirm F1→B1 + Always On (same as
   [../AZURE-AUTOMATION.md](../AZURE-AUTOMATION.md) Step 7).
4. **Notification:** Action Group blade → *Test action group* → Email → confirm
   delivery (check spam on the first send).
5. **New-project reuse:** add a second app to the JSON (or a throwaway app) and
   re-run to prove multi-app deployment.

---

## Relationship to the other files in this repo

- `../AZURE-AUTOMATION.md` — the **manual** portal walkthrough this template
  automates. Still useful as a conceptual reference and for one-off/portal setups.
- The generic runbook here is behavior-compatible with the manual runbook: a
  `ScalerApps` value of the single example record reproduces today's behavior.
