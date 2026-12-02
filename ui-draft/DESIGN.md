# Azure Plan Scheduler — UI draft

Draft of a WPF desktop app that sets up and monitors the scaler across tenants.
Open [mockup.html](mockup.html) to click through it. The mockup holds sample data
(partly a snapshot from 30 November 2026; the "Testing" schedule is invented) and
its action buttons do not call Azure.

## Decisions so far

- WPF on .NET 10. UI text and code in English.
- Azure SDK for .NET instead of calling the CLI.
- Azure Automation stays as the scheduler; the app does not need to be running.
- The OpenWRT router is no longer part of the solution.
- Sign-in per tenant through the Azure CLI first. No client secrets in the app.
- Every app has a schedule: a new one or an existing one. A schedule lists its apps.
- Look follows `ng-material-kit`: cyan primary, side menu, cards, status tags,
  light and dark.

## Screens

| Screen | Purpose | Changes Azure |
|---|---|---|
| Resources | App Services, SQL databases, PostgreSQL and MySQL servers from every sign-in, filtered by subscription | No |
| Database | Current and scheduled settings, saved settings with restore, email | On request or save |
| Server | PostgreSQL or MySQL: optional scheduled stop and start, checks, email | On request or save |
| Setup (from Resources) | Four steps: app and Automation account, schedule, review changes, apply and test | Only in step 4 |
| Detail › Overview | State, checks, run history, restart, stop, manual up/down | Yes, on request |
| Detail › Settings | Plan tier and instances; App Service settings | On save |
| Schedules | Create, edit, enable, delete; move apps between schedules | Yes |
| Alerts | Enable or disable, results to notify, recipients, test email | Yes |
| Usage and limits | Job minutes per hosting subscription; schedule and alert limits per Automation account | No |
| Accounts | Sign in and out; tenants, subscriptions and the Automation account of each | No |

Every change to Azure asks for confirmation and names the resource. Saving
settings first shows old and new values.

## Settings in the first version

Plan: tier, instance count. App: Always On, HTTPS only, minimum TLS, HTTP/2,
session affinity, health check path, FTP access; restart and stop.

Options the current tier does not support are disabled with the reason. App
settings and connection strings are left out because they hold secrets.

## Sign-in and permissions

First start shows **Set up sign-in**, reachable later from Accounts. Each tenant
chooses its own method, so tenants do not depend on each other.

| Method | How |
|---|---|
| Azure CLI session (default) | `AzureCliCredential` with `Subscription`. Needs the CLI and `az login`, no registration |
| Own app registration (optional) | `InteractiveBrowserCredential` with the tenant's client ID, system browser |

The step can be skipped. A tenant with a registration lists its subscriptions
through it; every other tenant comes from `az account list`. A tenant that fails
is reported and does not hide the others.

The sign-in screen has one entry per tenant: those saved, those the Azure CLI
knows, and any added by ID. For each:

- **Create** makes a registration in that tenant and fills in its client ID.
- **Sign in** saves the tenant only when it works; a failure changes nothing.
- **Use the Azure CLI for this tenant** keeps the client ID for later.
- **Remove registration** forgets the client ID and the sign-in record. The entry
  in the token cache stays.

Saved sign-ins are checked without opening a browser. While one answers for the
client ID shown, **Create** and **Sign in** are disabled; **Create** stays
available if the ID is shared with another tenant. One account per tenant. Two
tenants may share a client ID; the screen then says that both depend on one
registration.

### Add an account

Offered on Accounts and on the sign-in screen, only when the Azure CLI is
installed. It runs `az login` without a console, so a new account's tenants appear
with no ID to type. For that command alone the app sets
`AZURE_CORE_LOGIN_EXPERIENCE_V2=off` (no subscription question) and
`AZURE_CORE_ENABLE_BROKER_ON_WINDOWS=false` (browser instead of the Windows
account window). The CLI's default subscription is read before and set back after.
An account without a subscription is not listed. The installed CLI (2.92) reads
both variables. A sign-in from the button has run with an account that has no
subscription, and the CLI's message was shown; adding an account with one, and
setting the default back afterwards, are still to be tried.

- <https://learn.microsoft.com/en-us/cli/azure/authenticate-azure-cli-interactively>
- <https://learn.microsoft.com/en-us/cli/azure/azure-cli-configuration>

### Advantages of an own registration

- No Azure CLI needed on the PC.
- Microsoft recommends registering the app for production (without a client ID the
  browser credential uses an Azure development application).
- Administrators can manage consent for this app on its own.
- Sign-ins and consent screens carry the app's name. Check in testing, including
  sign-in logs and Conditional Access.

Costs: someone must be allowed to register it; other organizations may require
administrator consent, especially because the app is not publisher verified (an app
registered with a personal Microsoft account cannot be verified). It does **not**
narrow what the app can do: `user_impersonation` acts with the user's Azure roles.

### Registration

| Setting | Value |
|---|---|
| Accounts | Any organization and personal Microsoft accounts (`AzureADandPersonalMicrosoftAccount`). A single-tenant setting is still to be tried with personal accounts |
| Platform | Mobile and desktop applications, `http://localhost` |
| Public client flows | Allowed |
| Permission | Azure Resource Manager (`797f4846-ba00-4fd7-ba43-dac1f8f63013`), delegated `user_impersonation` (`41094075-9dad-400e-a0bd-54e686782033`) |
| Secret | None |

The two IDs are Microsoft's, the same in every tenant. The registration also needs
`api.requestedAccessTokenVersion` 2, required for personal accounts. The app can
create it through the CLI session, after showing it and asking for confirmation: it
looks for one with the same name, then sends the request to Microsoft Graph. Or
the user follows the portal steps and pastes the client ID. The client ID is stored
in local settings, not in the repository.

Browser sign-in keeps tokens in the encrypted cache of Azure Identity. The app
stores only the record naming the account, one file per tenant. The browser
sign-in saves tokens without Continuous Access Evaluation, so the app always asks
for that kind, including for the Azure libraries. One registration has been
created, signed in to from two tenants and used to read both; one tenant on it and
the other on the CLI has been read too. A separate registration in a second tenant
is still to be tried.

A sign-in that names no tenant was tried with a personal account and refused by
Microsoft, so a tenant is chosen from the CLI list or typed.

- <https://learn.microsoft.com/en-us/graph/api/application-post-applications>
- <https://learn.microsoft.com/en-us/graph/api/resources/apiapplication>
- <https://learn.microsoft.com/en-us/entra/identity-platform/scenario-desktop-app-registration>
- <https://learn.microsoft.com/en-us/entra/identity-platform/publisher-verification-overview>
- <https://learn.microsoft.com/en-us/cli/azure/ad/app>

### Roles

Either way, the user's Azure roles decide what works:

| Task | Needs |
|---|---|
| List and view | Read access, such as `Reader` |
| Manual scaling and settings | Write access to the resource, such as `Web Plan Contributor` and `Website Contributor` |
| Create the Automation account | Contributor on its resource group |
| Assign roles to its identity | `Owner`, `User Access Administrator` or `Role Based Access Control Administrator`; `Contributor` cannot |

Without permission to assign roles, the app shows the commands for an
administrator to run once, checks the result and continues.

An app's screen names the other service principals that hold a role on the app or
its plan, with the name and end date of each client secret and certificate; ended
ones and those ending within 30 days are marked. Values are never read. This comes
from Microsoft Graph with the Azure CLI session of the tenant, because the app's
own registration asks only for Azure. A registration in another tenant is
reported as not visible. Managed identities are named only.

- <https://learn.microsoft.com/en-us/graph/api/serviceprincipal-get>
- <https://learn.microsoft.com/en-us/graph/api/application-get>
- <https://learn.microsoft.com/en-us/graph/api/resources/passwordcredential>

- <https://learn.microsoft.com/en-us/dotnet/api/azure.identity.azureclicredentialoptions>
- <https://learn.microsoft.com/en-us/azure/role-based-access-control/built-in-roles/privileged>

## Tenants and subscriptions

Hierarchy: sign-in › tenant › subscription › resource. An Automation account is
hosted in one subscription and can run resources of any subscription in the same
tenant. Another tenant needs its own.

| Counted per | What |
|---|---|
| Hosting subscription | Free job minutes (500 a month) |
| Subscription of the email service | Sending limits |
| Automation account | The app's schedule and alert limits; backup alert; runbook and identity |
| Resource's own subscription | The resource's cost; roles for the identity |
| Unconfirmed | Free alert time series and alert emails |

- Default: one shared Automation account per tenant, in a subscription the user
  chooses. More can be added for extra free minutes or separation.
- A shared account may mix subscriptions in one schedule. An account kept for one
  subscription only offers that subscription's resources.
- Before setup, check that the user can assign roles in the resource's
  subscription.
- If the hosting subscription is disabled, every schedule in its accounts stops;
  show this on the Accounts screen.
- Sources: <https://learn.microsoft.com/en-us/azure/automation/overview>,
  <https://learn.microsoft.com/en-us/azure/communication-services/concepts/service-limits>

## Schedules

A schedule has a name, days, up and down times, time zone, the other-tier option
and an enabled switch. It lives in one Automation account, so it is shared only
among resources that account runs.

Mapping to Azure:

- Each schedule becomes two Automation schedules, `<name>-up` and `<name>-down`.
- Each is linked to the runbook with `Direction` and a new `Schedule` parameter.
- Each record in `ScalerApps` gains a `Schedule` field; the runbook acts only on
  the matching records.
- Manual up/down for one app calls Azure directly.
- Two apps on the same plan must use the same schedule, since the tier belongs to
  the plan. The app blocks any other choice.

The production account today has `weekday-up` and `weekday-down` and an app list written inside
the runbook. Moving it means publishing the new runbook and the `ScalerApps`
variable, creating the new schedules, then removing the old two, so that both
sets never run together.

## Plan on another tier

Someone may raise a plan (for example to B2, S1 or P1v3) between runs. The
current runbook ignores this: scale-up replaces the tier with B1, and scale-down
turns Always On off and then asks for F1, so a rejected change leaves Always On
off on the higher tier.

New behavior, chosen per schedule:

| Option | When the tier is neither of the schedule's two |
|---|---|
| Skip and notify (default) | Change nothing and report it |
| Scale down, restore later | Save tier and instance count, scale down, restore them at scale-up |
| Always apply the schedule | Apply the scheduled tier |

Before any change, the runbook reads the plan and checks what may block F1: more
than one instance, custom domain or TLS binding, deployment slots, virtual
network integration, other apps on the plan. If something blocks it, it changes
nothing and reports why. Confirm each blocker against Azure during testing.

## Runbook runtime

Read in Microsoft's documentation on 2026-12-01:

| Runtime | State |
|---|---|
| PowerShell 7.2 | Retired by Azure Automation on 30 September 2026. Runbooks "may continue to run" but get no security updates or support. Community support ended 8 November 2024 |
| PowerShell 7.4 | Still listed as supported by Automation; community support ended 10 November 2026 |
| PowerShell 7.6 (LTS) | Generally available in Automation since July 2026; community support until 14 November 2028; default Az module 15.1.0 |

The production runbook is `PowerShell72` on the system runtime environment
`PowerShell-7.2` (Az 11.2.0), so it runs but is unsupported. **Version 2 targets
PowerShell 7.6.** Moving production waits for phase 6, unless it is worth doing
sooner as a separate change.

Deploying a 7.x runbook by REST, api-version `2024-10-23`:

- No system runtime environment exists for 7.4 or later. Create one:
  `PUT .../runtimeEnvironments/<name>` with `properties.runtime`
  (`language` `PowerShell`, `version` `7.6`) and `properties.defaultPackages`.
- Create the runbook with `runbookType` `PowerShell` and `runtimeEnvironment` set
  to that name. Upload the script with `PUT .../runbooks/<name>/draft/content`
  (`text/plain`), then `POST .../publish`.
- Variables: `PUT .../variables/<name>` with `properties.value` as a string, so
  the JSON of `ScalerApps` is serialized to text and quoted. One value holds at
  most 1,048,576 characters; the limit on variables per account was not found.
- Managed identity: `Connect-AzAccount -Identity`.

Tried on a test account on 2026-12-01 with `automation-template/test-runtime.ps1`:

- The runtime environment call accepted version `7.6` and an Az package of
  `15.1.0` (Azure stores the package name as `az`).
- A runbook of type `PowerShell` with `runtimeEnvironment` set, its content upload
  (`text/powershell`) and its publish all worked.
- One job completed on PowerShell 7.6.9 (Windows Server 2022) with Az 15.1.0,
  Az.Accounts 5.3.1, Az.Resources 9.0.0, Az.Websites 3.4.2 and Az.Automation 1.11.2.
  `Connect-AzAccount -Identity` signed in and `Invoke-AzRestMethod` ran (HTTP 200
  on a read that needs no role). The first job took about a minute to start.

Moving a runbook between runtimes, tried the same day with
`automation-template/test-migration.ps1` on a runbook shaped like the scaler's
(type `PowerShell72`, parameter `Direction`, one schedule and one link):

- A `PUT` of the runbook with type `PowerShell` and `runtimeEnvironment` set to the
  7.6 environment, then the content upload and a publish, moved it.
- The schedule and the link were untouched, with their parameters. The schedule
  then started a job by itself on PowerShell 7.6.9 with `Direction: Up`. The
  baseline run before the move was on PowerShell 7.2.0.
- Listing the links of an account gives no name for a link; its id is
  `properties.jobScheduleId`.

So moving production needs the 7.6 environment in its account, then the same `PUT`,
upload and publish of the runbook; its schedules and links stay as they are.

Still unconfirmed: that the scaler's own script behaves the same on 7.6 as on 7.2;
the schedule limit per account and the minimum interval.

- <https://learn.microsoft.com/en-us/azure/automation/automation-runbook-types>
- <https://learn.microsoft.com/en-us/azure/automation/whats-new>
- <https://learn.microsoft.com/en-us/azure/automation/automation-runtime-retirement-policy>
- <https://learn.microsoft.com/en-us/azure/automation/runtime-environment-overview>
- <https://learn.microsoft.com/en-us/powershell/scripting/install/powershell-support-lifecycle>
- <https://learn.microsoft.com/en-us/rest/api/automation/runtime-environments>
- <https://learn.microsoft.com/en-us/rest/api/automation/runbook/create-or-update>
- <https://learn.microsoft.com/en-us/azure/azure-resource-manager/management/azure-subscription-service-limits>

## Usage and limits

- **Job minutes:** sum of end minus start time of the month's jobs, across every
  Automation account in the subscription (follow `nextLink`), against 500 free
  minutes. It is an estimate; the Azure bill is the authority.
- **History:** the app saves each month's total locally, because Azure keeps job
  history for a limited time.
- **Limits:** maximum schedules and alert rules per Automation account, default 10
  each, editable. A schedule counts once, although it is two Automation schedules. At
  the limit, "New" is disabled with the reason. Changes made outside the app are
  counted and shown but cannot be blocked.
- The free alert allowance counts monitored time series, not rules, so one rule
  can use more than one.

## Resources

A resource is an App Service (with its plan), a SQL database, or a PostgreSQL or
MySQL flexible server. The schedule holds days, hours, time zone and the
other-tier option. **Each resource holds its own settings** for during and outside
hours, so one schedule can mix types.

## Databases

**Database scaling is optional and off by default**, switched on per database.
While off, the app only reads the database: no schedule entry, no saved settings,
no role assignment. Turning it off later removes the database from its schedule
and removes the role the app granted; it leaves the current tier unchanged and
says which one that is.

Single databases in the DTU model only:

| Supported (DTU) | Not supported (vCore) |
|---|---|
| Basic | General Purpose, including serverless |
| Standard | Hyperscale |
| Premium | Business Critical |

vCore databases and databases in elastic pools are listed but cannot be
scheduled. The setup screens offer only the DTU levels. If a scheduled database
has been moved to vCore, the runbook skips it and reports it, whatever the
other-tier option says; it never converts between the two models.

- Settings per period: service level, objective (DTU) and maximum data size.
- The app reads the available combinations from Azure for the database's region;
  the mockup list is a sample.
- At scale-up: restore the saved settings, or apply fixed values.
- Set the maximum size explicitly on every change.
- Before a smaller tier, check that used space fits and that backup retention is
  allowed (Basic: under 2 GB, at most 7 days). If not, change nothing and report.
- Scale down about ten minutes before the hour: each hour is billed at the highest
  tier used in it. So database times differ from app times; the schedule has a
  "databases scale down earlier" offset.
- Connections drop briefly at the switch.
- `SQL DB Contributor` can also delete databases. Test a custom role limited to
  reading and writing databases.
- Docs: <https://learn.microsoft.com/en-us/azure/azure-sql/database/single-database-scale>

## PostgreSQL and MySQL flexible servers

Scheduled stop and start, **optional and off by default**, per server. While off,
the app only reads it. Changing compute size is out of scope for now. There is no
such server in the current subscriptions, so the mockup rows are invented and this
needs a test server.

| | PostgreSQL | MySQL |
|---|---|---|
| Azure restarts a stopped server after | 7 days (from a sample message in the docs) | 30 days |
| Known blocks | Not in Ready state | Has a read replica |
| Notes | May restart briefly for monthly maintenance; Burstable can be slow to stop | |

- A stopped server is offline. Show this when enabling, and warn if an app that is
  known to use it stays running outside hours (the user marks which apps use it).
- Each run reads the state first; skip and report if it is not the expected one.
- Order: at scale-up, servers, then databases, then apps. At scale-down, apps
  first, then servers.
- "Start before scale-up" minutes need their own Automation schedule. Do not keep a
  job waiting for the server: waiting counts as job minutes.
- Confirm before building: charges while stopped, REST calls and API version,
  required permissions, and PostgreSQL limits with high availability or replicas.
- Docs: <https://learn.microsoft.com/en-us/azure/postgresql/flexible-server/how-to-stop-server>,
  <https://learn.microsoft.com/en-us/azure/mysql/flexible-server/how-to-stop-start-server-portal>

## Saved settings

Before a change, the runbook stores what it found, so it can be restored.

| Resource | Fields |
|---|---|
| Database | service level, objective, DTU, maximum size, short-term backup retention, differential backup interval, zone redundancy, backup storage redundancy |
| App Service plan | tier, instance count, Always On per app |

Each record also has the time, the run and the reason. Rules:

- Do not save when the resource already matches the outside-hours settings, so a
  repeated scale-down cannot overwrite the good copy.
- Remove nothing on a failed restore.
- Keep the last 10 records per resource in an Automation variable per resource;
  check the variable size limit during testing.

## Email per resource

The runbook sends it through Azure Communication Services Email with the managed
identity: enabled switch, recipients, and success, failure or skipped. Group
resources of one run with the same recipients into one message (free sender domain:
5 a minute, 10 an hour per subscription). An email error is logged and does not
change the result of the scaling. The role the identity needs is unconfirmed; test
it first.

## Backup alerts

The metric alert filters by runbook and job status only, so it covers a whole
Automation account. Keep one, on failures, for runs that break before the runbook
can send its own email.

## Structure

| Project | Contents |
|---|---|
| `Scaler.Core` | Azure access behind interfaces, deployment plan (preview, then apply), no UI |
| `Scaler.Wpf` | Views and view models (CommunityToolkit.Mvvm) |
| `Scaler.Tests` | Deployment plan and schedule logic |

Packages: `Azure.Identity` and `Azure.ResourceManager` with its `.AppService`,
`.Sql`, `.PostgreSql`, `.MySql` and `.Automation` libraries list the resources.
Details, Automation accounts, alerts and role assignments are read with a small
REST client that can only read. The runbook starts from
the one in `../automation-template/runbook/`. Confirm that each library covers the
call needed; where one does not, send the same REST request `deploy-rest.ps1` uses.

The app keeps no database. Azure holds the real state; locally it stores only the
list of accounts, the limits, monthly usage totals and the sign-in token cache
provided by `Azure.Identity`.

## Build order

See [../TODO.md](../TODO.md).
