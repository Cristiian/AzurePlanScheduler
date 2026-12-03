# Azure Plan Scheduler

Cuts Azure cost by scaling resources on a schedule. Repository:
<https://github.com/Cristiian/AzurePlanScheduler> (**public**).

## Status

| Part | State |
|---|---|
| Azure Automation scaler (App Service B1/F1 and Always On) | In production on one account, with the app list written inside the runbook |
| Second account (test app) | Deployment previewed with `deploy-rest.ps1`, never applied |
| OpenWRT router scripts | Retired and moved out of the repository, to the sibling folder `AzurePlanScheduler-legacy`. Their fate is decided at the end |
| WPF desktop app | Every screen except the setup wizard exists and reads Azure. The only write it can make is creating its own app registration, after confirmation. Creation, browser sign-in and reading with it worked in the test account |

## Layout

| Path | Contents |
|---|---|
| `ui-draft/DESIGN.md` | **Source of truth** for the app: screens and rules |
| `TODO.md` | Build steps by phase. Tick each box when the step is done and verified |
| `ui-draft/mockup.html` | Clickable mockup, sample data |
| `docs/RELEASE.md` | Release pipeline design |
| `automation-template/` | Generic runbook, `deploy-rest.ps1`, `deploy.ps1`, Bicep |
| `verify.ps1` | Read-only report of a live setup |
| `README.md`, `AZURE-AUTOMATION.md` | Project overview; manual portal guide |
| `.local/original/` | Ignored copy of earlier files with real values |
| `src/`, `tests/` | `Scaler.Core` (no UI), `Scaler.Wpf`, `Scaler.Tests` |

## Rules

### Public repository
- Never commit secrets. The client secret lives outside the repository, in
  `../AzurePlanScheduler-legacy/router/apps.conf`: never delete or overwrite it,
  and never copy it back in.
- Do not add subscription, tenant, client or principal IDs, email addresses or
  account names to committed files. Use placeholders such as `<subscription-id>`
  and `you@example.com`.
- Real values live in ignored files: `verify.local.psd1` and `*.local.json`.
- Use generic resource names (`my-app`, `second-app`) in committed files. The
  real names are listed in `CLAUDE.local.md`, which is not committed.
- Commit or push only when the user asks.
- No pull requests: merge finished branches straight into `main`.

### Live Azure
- Reading is fine. Ask before anything that changes Azure, naming the resource.
- `deploy-rest.ps1` previews by default; run `-Apply` only after confirmation.
- Do not run `deploy.ps1` or Bicep against the production account without warning:
  they replace its runbook and add a second alert.
- Name the subscription on every call. Do not switch the CLI default.
- Two schedulers must never act on the same plan.

## Decisions

- WPF on .NET 10, Azure SDK for .NET, MVVM with CommunityToolkit.Mvvm.
- **UI text, code and docs in English** (replaces the global rule of Spanish UI
  text for this project).
- Look follows `ng-material-kit`: cyan primary, side menu, cards, status tags,
  light and dark.
- Azure Automation is the scheduler. The app configures and monitors it and need
  not be running.
- Interactive sign-in per tenant. Each tenant uses the Azure CLI or an app
  registration of its own, so tenants do not depend on each other. No client
  secrets in the app.
- A schedule holds days and hours. Each resource has its own settings and uses a
  new or an existing schedule.
- Databases: DTU only (Basic, Standard, Premium), never vCore. Database scaling
  and PostgreSQL/MySQL stop and start are optional and off by default.
- Time zone for current resources: `America/Mexico_City`.

## Commands

```powershell
.\verify.ps1                                      # read-only report
Get-Help .\automation-template\deploy-rest.ps1 -Examples
```

```powershell
dotnet test AzurePlanScheduler.slnx
dotnet run --project src/Scaler.Wpf
```

The publish and start-up check used for releases are in `docs/RELEASE.md`.

## Pitfalls already hit

- Windows PowerShell 5.1: `$PSScriptRoot` is empty in parameter defaults under
  `-File`.
- `az` is a `.cmd` file: an `&` inside a URL argument splits the command.
- Runbook: call `Invoke-AzRestMethod` with `-Uri`, not `-Path`
  (`MissingApiVersionParameter`).
- Always On needs Basic or higher and the `Website Contributor` role on the app;
  `Web Plan Contributor` covers only the plan.
- The current runbook turns Always On off before asking for F1, so a rejected
  change leaves it off. `DESIGN.md` describes the fix.

- A view needs its `.xaml.cs` calling `InitializeComponent`, or it is blank with
  no error. The smoke test checks this.
- Azure's list of App Service plans reports zero apps: count the listed apps.
- Run Azure Identity calls off the UI thread (`Task.Run`). A browser sign-in
  started on it froze the window until the sign-in ended.
- The Azure SDK clients ask for CAE tokens, cached apart from the ones a browser
  sign-in saves. Silent credentials go through `SavedSignInCredential`, or every
  list says "sign-in needed" right after signing in.
- `ArmRest` only reads, and sends the token only to `management.azure.com`. Keep
  writes in separate, confirmed services.
- `DirectoryReader` only reads Microsoft Graph, always with the Azure CLI session:
  a tenant's own registration has permission for Azure alone.
- Job minutes are totalled per UTC month, so an evening run can fall in the next.
- A registration that accepts personal accounts needs
  `requestedAccessTokenVersion` 2.
- Use one `AzureCliCredential` per subscription (`Subscription` option), so the
  right account answers when the CLI holds several.
- Tests and render tools must not create the `App` class: processing its
  dispatcher runs the real start-up. Use a plain `Application`, and pass a
  temporary `AppPaths` so user files are not touched.

- A runbook in state `Edit` still has its published version; the portal's editor
  saves a draft just by being used.
- Creating an Automation schedule ignores `isEnabled: false`: it comes out on.
  Switch a schedule with a PATCH after every PUT (`ScheduleWrites.Switch`).

## Verified or not

Mark Azure behavior as confirmed only after reading Microsoft's documentation or
testing it. `DESIGN.md` lists what is still unconfirmed.
