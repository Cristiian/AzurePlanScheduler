# Azure Plan Scheduler

Cut Azure costs by scaling resources on a schedule: for example, keep an App
Service plan on **Basic B1** during working hours and on **Free F1** at night and
on weekends.

## Status

| Part | State |
|---|---|
| Azure Automation scaler for App Service (tier and Always On) | Working |
| Deployment templates | CLI script previewed; not yet applied. PowerShell module and Bicep versions not run |
| Windows desktop app (WPF, .NET 10) | Shows resources, their details, schedules, alerts and job usage. It reads only; creating schedules and changing resources are not built yet |
| Release pipeline | Designed; not yet added |

## Planned app

Manage schedules across several tenants and subscriptions:

- App Service plans and apps, with settings.
- Azure SQL databases in the DTU model (optional), restoring the previous service
  level, DTU and maximum size.
- PostgreSQL and MySQL flexible servers, scheduled stop and start (optional).
- Schedules shared between resources, email per resource, usage and limits.

Details: [design](ui-draft/DESIGN.md) and [mockup](ui-draft/mockup.html) (open the
file in a browser).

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

Needs Windows and the .NET 10 SDK. To read Azure, install the Azure CLI and run
`az login`. A tenant can instead sign in with an app registration of its own;
that is optional and chosen tenant by tenant.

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

## Secrets and local files

Never commit credentials or identifiers. These are ignored by Git:

| File | Holds |
|---|---|
| `apps.conf`, `notify.conf`, `.msmtprc` | Credentials and addresses of older scripts |
| `verify.local.psd1`, `*.local.json` | Your resource identifiers |
| `.local/` | Local copies of earlier files |
