# Azure Plan Scheduler

Cut Azure costs by scaling resources on a schedule: for example, keep an App
Service plan on **Basic B1** during working hours and on **Free F1** at night and
on weekends.

Azure Automation runs the schedule in your own subscription. The Windows app sets
it up and watches it, and does not need to be running.

## Status

| Part | State |
|---|---|
| Azure Automation scaler for App Service (tier and Always On) | Working |
| Windows desktop app (WPF, .NET 10) | Shows resources, schedules, alerts and job usage; sets up, edits and removes App Service schedules; restarts, stops and scales on request; edits settings and backup alerts |
| Deployment without the app | CLI script applied to a test account; PowerShell module and Bicep versions not run |
| Releases | [`v0.1.0`](https://github.com/Cristiian/AzurePlanScheduler/releases/tag/v0.1.0) published, not code-signed |

Still planned: Azure SQL databases in the DTU model, PostgreSQL and MySQL
flexible servers (stop and start), and an email per resource. The app already
lists those resources. Details: [design](ui-draft/DESIGN.md) and
[mockup](ui-draft/mockup.html) (open the file in a browser).

## User guide

### Download

Each release on the
[Releases page](https://github.com/Cristiian/AzurePlanScheduler/releases) has two
builds for 64-bit Windows. There is nothing to install: run the file.

| File | Take it when |
|---|---|
| `AzurePlanScheduler-<version>-win-x64.exe` | Usual choice. Includes .NET |
| `AzurePlanScheduler-<version>-win-x64-requires-dotnet.exe` | The PC already has the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) |

### Verify a download

The files are not code-signed, so Windows SmartScreen warns the first time.
Verify the file before choosing **More info**, then **Run anyway**.

Compare the file's hash with the one in the `.sha256` file of the same release:

```powershell
(Get-FileHash .\AzurePlanScheduler-<version>-win-x64.exe -Algorithm SHA256).Hash.ToLower()
```

The hash shows the download is complete. To also check that GitHub Actions built
the file from this repository, use the [GitHub CLI](https://cli.github.com/):

```powershell
gh attestation verify .\AzurePlanScheduler-<version>-win-x64.exe -R Cristiian/AzurePlanScheduler
```

### Sign in

The first start shows **Set up sign-in**; **Accounts** reaches it later. Each
tenant picks its own method:

| Method | Needs |
|---|---|
| Azure CLI session (default) | The [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli-windows) and `az login`, or the app's **Add an account** button |
| Own app registration (optional) | A registration in the tenant. The app can create it through the CLI after asking, or you create it in the portal and paste its client ID. It has no secret |

The app never asks for a password itself and stores no client secret. It acts
with your own Azure roles:

| To | You need |
|---|---|
| List and view | Read access, such as `Reader` |
| Scale by hand or change settings | Write access, such as `Web Plan Contributor` and `Website Contributor` |
| Create the Automation account | `Contributor` on its resource group |
| Set up or remove a schedule | Also `Owner`, `User Access Administrator` or `Role Based Access Control Administrator`, to assign or delete roles. `Contributor` cannot |

### Put an app on a schedule

In **Resources**, press **Set up** on an App Service. Four steps:

1. **Application:** use an Automation account or create one.
2. **Schedule:** days, hours, time zone, the tier during and outside hours, and
   what to do if the plan is found on another tier.
3. **Review changes:** every change is listed. Nothing has been written yet.
4. **Apply and test:** apply, then run one scale up and one scale down. **These
   tests really scale the plan**, and the app may not answer for a few minutes.
   The schedule is created switched off and can be switched on after both pass.

Before you choose the tiers:

- The tier belongs to the **plan**, so it affects every app on it.
- Free F1 has no Always On, limits daily CPU time and does not allow some
  features, such as custom domains. The first step lists what may block it.
- A paid tier during hours costs more than staying on F1 all the time.
- The plan and its apps must be in the same resource group.
- Do not leave another scheduler acting on the same plan.

### What it creates in Azure

An Automation account (if you do not pick one) with a managed identity; the roles
`Web Plan Contributor` on the plan and `Website Contributor` on each app for that
identity; the variables `ScalerApps` and `ScalerState`; a PowerShell 7.6 runtime
environment; the runbook `Scale-Resources`; and two schedules, `<name>-up` and
`<name>-down`. Azure Automation may charge for job minutes beyond its free
amount.

### Afterwards

| Screen or button | Use |
|---|---|
| Resources: **Reconfigure**, **Enable**, **Disable**, **Remove** | Change, pause or take out the schedule of an app. **Remove** keeps the plan's current tier and the Automation account |
| An app's page | Run history, restart, stop, scale by hand, edit settings |
| Schedules | New, edit and delete schedules |
| Alerts | An Azure alert for failed jobs. A new email address must be verified with the code Azure sends |
| Usage and limits | Job minutes per subscription, and limits per Automation account |

Every change asks for confirmation first.

### Files on your PC

Settings, logs and the record of each browser sign-in are in
`%LOCALAPPDATA%\AzurePlanScheduler`. Sign-in tokens are kept in the encrypted
cache of the Azure Identity library, or by the Azure CLI. To remove the app,
delete the exe and that folder; what it created in Azure stays until you remove
it.

## Repository

| Path | Contents |
|---|---|
| [`AZURE-AUTOMATION.md`](AZURE-AUTOMATION.md) | Set up the scaler by hand in the Azure portal |
| [`automation-template/`](automation-template/README.md) | Runbook and deployment scripts |
| `verify.ps1` | Read-only report of a live setup |
| [`ui-draft/`](ui-draft/DESIGN.md) | App design and mockup |
| [`docs/RELEASE.md`](docs/RELEASE.md) | Release pipeline for the exe |
| [`TODO.md`](TODO.md) | Steps to build the app |
| `src/`, `tests/` | The app and its tests |
| `CLAUDE.md` | Instructions for Claude Code |

Resource names in the guides and mockup (such as `my-app`) are examples.

## Build the app

Needs Windows and the .NET 10 SDK.

```powershell
dotnet test AzurePlanScheduler.slnx
```

```powershell
dotnet run --project src/Scaler.Wpf
```

## Quick start: the scaler without the app

Requirements: Windows PowerShell 5.1 or later, the Azure CLI, and permission to
assign roles on the resources.

1. Sign in:

   ```powershell
   az login --tenant <tenant-id>
   ```

2. Describe the apps. Copy the example and fill in your values:

   ```powershell
   Copy-Item .\automation-template\apps.example.json .\automation-template\apps.mine.local.json
   ```

3. Preview the deployment. Nothing changes without `-Apply`:

   ```powershell
   .\automation-template\deploy-rest.ps1 -SubscriptionId <subscription-id> -ResourceGroup <resource-group> -AutomationAccountName <name> -AppsConfigPath .\automation-template\apps.mine.local.json -NotifyEmail you@example.com
   ```

4. Run the same command with `-Apply`, test the runbook with `Down` and `Up`, then
   run it again with `-Apply -WithSchedules`.

Free F1 has no Always On and limits daily CPU time. A plan's tier applies to every
app on it.

### Check a live setup

Copy `verify.local.example.psd1` to `verify.local.psd1`, fill it in, and run:

```powershell
.\verify.ps1
```

## License

[MIT](LICENSE). The app changes resources in your Azure subscription and can
affect their cost and availability; it comes with no warranty.

## Secrets and local files

Never commit credentials or identifiers. These are ignored by Git:

| File | Holds |
|---|---|
| `apps.conf`, `notify.conf`, `.msmtprc` | Credentials and addresses of older scripts |
| `verify.local.psd1`, `*.local.json` | Your resource identifiers |
| `.local/` | Local copies of earlier files |
