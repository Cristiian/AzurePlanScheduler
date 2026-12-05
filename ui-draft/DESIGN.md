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
| Setup (from Resources) | Four steps: app and Automation account, schedule, review changes, apply and test. **Set up** for a plan no account lists, **Reconfigure** for one on a version 2 schedule (account and schedule fixed, the rest editable), disabled for one on a version 1 list | Only in step 4 |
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

A schedule has a name, days, up and down times, time zone and an enabled switch.
The other-tier option is not part of it: each resource has its own. It lives in one Automation account, so it is shared only
among resources that account runs.

Switching (confirmed live, 2026-12-02): a schedule created with `isEnabled: false` in the PUT
came out switched on, and had no further write. The on/off state is therefore always set with a
PATCH after a PUT.

Editing an existing schedule (tried on a disabled test schedule, 2026-12-02): a PUT of the same
schedule with a new start time changes it and keeps its link to the runbook; it need not be
deleted. Days and time zone change the same way (tried from the app on a disabled schedule).
Doing it on an enabled schedule is still to be tried.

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

New behavior, chosen per resource (per plan), so plans on one schedule can
differ:

| Option | When the tier is neither of the resource's two |
|---|---|
| Skip and notify (default) | Change nothing and report it |
| Scale down, restore later | Save tier and instance count, scale down, restore them at scale-up |
| Always apply the schedule | Apply the scheduled tier |

Before any change, the runbook reads the plan and checks what may block F1: more
than one instance, custom domain or TLS binding, deployment slots, virtual
network integration, other apps on the plan. If something blocks it, it changes
nothing and reports why. Confirm each blocker against Azure during testing.

## ScalerApps format (version 2)

*Draft for review.* The Automation variable `ScalerApps` holds one JSON object. The
app writes it and the runbook reads it; nobody edits it by hand. Days and times are
not in it: they live in the Automation schedules, which stay the one place to read
them. The runbook version 1 format (a bare array of apps) is not read by version 2;
it stops with a message that says so.

```json
{
  "Version": 2,
  "Resources": [
    {
      "Type": "AppServicePlan",
      "Schedule": "weekday",
      "OtherTier": "Skip",
      "SubscriptionId": "<subscription-id>",
      "ResourceGroup": "my-app-rg",
      "Plan": "my-app-plan",
      "Sites": [ { "Name": "my-app", "AlwaysOn": true } ],
      "Up":   { "Sku": "B1", "Tier": "Basic", "Instances": 1 },
      "Down": { "Sku": "F1", "Tier": "Free" }
    }
  ]
}
```

| Field | Meaning |
|---|---|
| `Version` | `2`. A higher number stops the runbook, so an old runbook never half-reads a new format |
| `Resources[].OtherTier` | What to do when the tier is neither `Up` nor `Down`: `Skip` (default), `RestoreLater` or `Apply`, as in Plan on another tier. It belongs to the resource, so plans on one schedule can differ |
| `Resources[].Type` | `AppServicePlan` now. `SqlDatabase` and `FlexibleServer` come with phases 8 and 9; a type the runbook does not know is skipped and reported |
| `Resources[].Schedule` | The schedule that runs it; its Automation schedules are `<name>-up` and `<name>-down`. A job acts only on records with its schedule's name. Days and times are not stored here, so there is no separate schedule list |
| `Plan` and `Sites` | The record is the plan, because the tier belongs to it. Each site keeps its own `AlwaysOn` (default `true`). A plan appears once, and every app on it is in `Sites` |
| `Up` and `Down` | The settings during and outside hours: `Sku`, `Tier` and, for `Up`, an optional `Instances`. `Down` never sets instances: Free allows one, and more than one blocks the change |

A resource that is not in the list is not scheduled, which is how a database or a
server stays off.

The runbook takes `Direction` (`Up` or `Down`), `Schedule` (required) and an optional
`Kinds` (types to act on, default all), kept for the extra Automation schedules that
databases and servers will need to run earlier. Before any change it reads the whole
variable and checks it: valid JSON, `Version`, required fields, known `Direction` and
`OtherTier`, `Up` and `Down` skus that differ, and no plan twice. If a check fails it changes
nothing.

**What the runbook does with an App Service plan** (the tier read just before acting):

| Direction | Tier now | Skip | RestoreLater | Apply |
|---|---|---|---|---|
| Up | `Up` sku | Nothing, Always On is made sure | same | same |
| Up | `Down` sku | Scale up | Scale up, or with a saved copy restore that tier and instance count instead | Scale up |
| Up | Another | Report only | Report only | Scale up |
| Down | `Down` sku | Nothing | Nothing | Nothing |
| Down | `Up` sku | Scale down | Scale down | Scale down |
| Down | Another | Report only | Save tier, instances and Always On, then scale down | Scale down |

Scaling down, in this order: read the plan and the sites; run the checks that may block
F1; if any blocks, change nothing and report why; remember each site's Always On; turn
it off; change the tier; if the tier change is refused, put Always On back as it was
and report the failure. A rejected change never leaves Always On off.

Each run prints **one result line per resource**, as JSON, so the app can show it:
`Schedule`, `Direction`, `Type`, `Resource`, `SubscriptionId`, `Outcome` (`Changed`,
`Unchanged`, `Skipped` or `Failed`), `Reason`, `Before` and `After`. The job fails at
the end if any resource failed, after every resource was tried.

The runbook remembers things in a second variable, `ScalerState`, a JSON object by
`subscription/resource group/plan`. It must exist (`{}`; the deployment creates it and never
writes it again). Each plan has:

- `History`: the settings just before each change (time, direction, schedule, sku, tier,
  instances, and each listed site's Always On), the last 10. If it cannot be saved, the
  runbook changes nothing and reports the plan as failed.
- `Restore`: with `RestoreLater`, the tier the plan was on before it was scaled down, put
  back at the next scale up and then cleared. A copy that was never restored is not
  replaced by a newer one (the newer tier stays in the history only), so the good copy is
  never lost.

Both are read and written with `Get-AutomationVariable` and `Set-AutomationVariable`.

The runbook is `automation-template/runbook/Scale-Resources.ps1`, tested by
`automation-template/tests/Scale-Resources.Tests.ps1` (Pester 5, Azure calls mocked).

Confirmed on 2026-12-01, on the test account (PowerShell 7.6.9): `Get-AutomationVariable` and
`Set-AutomationVariable` work; Down on F1 reported `Unchanged`; Up went F1 to B1 with Always On
turned on; Down went back to F1 with Always On turned off first; each change saved its snapshot
in `ScalerState`.

Unconfirmed: that each F1 blocker above is one Azure really enforces (instances, slots, virtual
network, custom domain, other apps on the plan; the test app had none, so only the clear case ran);
a refused tier change on a live plan; `RestoreLater` live; how
the schedule limit per account applies to the two or three Automation schedules that
one schedule of the app needs.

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
MySQL flexible server. The schedule holds days, hours and time zone. **Each resource holds its own settings** for during and outside
hours, and its own other-tier option, so one schedule can mix types.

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

### Free offer

Read in Microsoft's documentation on 2026-12-03. A schedule cannot move a database
between DTU and the free offer.

| Topic | Rule |
|---|---|
| What it is | A General Purpose serverless (vCore) database |
| Existing database | Cannot be converted or restored into it: new databases only |
| Allowance | 100,000 vCore seconds, 32 GB data and 32 GB backup per database and month; 10 databases per subscription |
| Allowance used up | The database pauses until next month, or the extra use is billed. After choosing billing, pausing cannot be chosen again |
| Leaving it | Moving to Hyperscale or Business Critical drops the offer for good. Moving to DTU, or returning to the offer, is not documented |
| Limits | No SLA, elastic pools or failover groups; with pausing, backups are kept 7 days at most |

- The runbook leaves free databases alone, like any vCore database: they pause on
  their own. The documentation gives a fixed auto-pause delay of 15 minutes; a
  live free database showed 60.
- At a minimum of 0.5 vCore the allowance covers about 55 hours awake per month,
  so it does not suit a database with connections around the clock.
- Docs: <https://learn.microsoft.com/en-us/azure/azure-sql/database/free-tier>,
  <https://learn.microsoft.com/en-us/azure/azure-sql/database/free-tier-faq>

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

**Read on 2026-12-03** (Microsoft's documentation, and the role list of a test
subscription); nothing has been sent yet:

| Subject | Finding |
|---|---|
| Price | 0.00025 USD per email plus 0.00012 USD per MB, called illustrative on the pricing page; no monthly fee is mentioned. Setting up an email domain is free |
| Resources | Provider `Microsoft.Communication`; an Email Communication Service with the `AzureManagedDomain` domain; a Communication Services resource that lists it in `linkedDomains`. Location `Global`; the only data location the pages use is `United States` |
| Sender | `donotreply@<guid>.azurecomm.net`; the user name cannot be changed on an Azure domain |
| Limits (Azure domain) | 5 a minute and 10 an hour per subscription, not raisable; 50 recipients and 10 MB a message |
| Send | `POST {endpoint}/emails:send?api-version=2025-09-01`, answered 202 with an `Operation-Location` to poll |
| Token | Scope `https://communication.azure.com//.default`, from the source of the JavaScript and Python libraries; no documentation page read states it |
| Role | No built-in role was found that only sends. `Communication and Email Service Owner` also deletes and reads keys. The SMTP page documents a custom role with `CommunicationServices/Read`, `CommunicationServices/Write` and `EmailServices/write`; whether the REST send needs all three is untested |

Sources: <https://learn.microsoft.com/en-us/azure/communication-services/concepts/email-pricing>,
<https://learn.microsoft.com/en-us/azure/communication-services/concepts/service-limits>,
<https://learn.microsoft.com/en-us/azure/communication-services/quickstarts/email/send-email-smtp/smtp-authentication>,
<https://learn.microsoft.com/en-us/rest/api/communication/email/email/send>,
<https://learn.microsoft.com/en-us/azure/communication-services/quickstarts/email/connect-email-communication-resource>

## Backup alerts

The metric alert filters by runbook and job status only, so it covers a whole
Automation account. Keep one, on failures, for runs that break before the runbook
can send its own email.

The app edits it on the Alerts page. Recipients live in the **action group**, which other
alerts may use, so those are named before the recipients change; other receivers of the group
are kept. Switching on or off and the job results are written with a PATCH of the rule, using
the rule's own condition. An alert that notifies several groups keeps its recipients (portal
only). A new alert is `<account>-jobs` with the action group `<account>-alerts`, failures only
by default, never overwriting one that exists. The test email is the action group's
`createNotifications` call, accepted asynchronously.

**Email verification** (found live on 2026-12-02): a new address is `VerificationPending` until a
one-time code Azure emails it is entered within 30 minutes of saving the group (expired: Resend in
the portal; Microsoft's action group page). Until then Azure refuses a test with "There are no
valid receivers in the request", from the app and from Azure CLI alike. The state is read from
action groups with api-version `2026-03-01-preview`; a receiver from before the rule reads
`LegacyAllowed`. The app shows the pending addresses on the alert's card and does not send them a
test.

Read in Microsoft's REST reference on 2026-12-02: the documented versions differ from the ones
the app uses (`2018-03-01` for rules, `2023-01-01` for groups), and the pages do not say whether
a patched condition merges or replaces, nor which role a test notification needs. Tried on a
test account: creating, the test notification (after verification), and patching the rule's own
condition and `enabled`, which kept the rest of the rule. Changing recipients is not tried.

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

## Setup service

`Scaler.Core/Setup` holds what the Setup screen uses, with no UI:

| Part | Does | Writes |
|---|---|---|
| `SetupStateReader` | Reads the provider, the account, its variables, runtime environment, runbook, schedules, links and the identity's roles; asks Azure whether the signed-in person may create the account and assign the roles. Stops if anything cannot be read | No |
| `SetupPlanner` | Turns the choices and that state into the change list (create, update, exists, pending) and the blockers. The same plan is reviewed and applied | No |
| `SetupConfirmation` | The person's yes to one plan without blockers; the applier takes nothing else | No |
| `SetupApplier` | Applies the confirmed plan in order and stops at the first failure; starts a test job and reads its result line; creates the schedule and its links with the rest, switched off, and switches it on only when asked after both tests passed | Yes, through `ArmWriter` |
| `ScalerAppsFile` | Reads and writes the `ScalerApps` variable: adds or replaces one plan and keeps everything else | No |
| `AutomationRemover` | Takes one plan out: its `ScalerApps` entry, its schedule when it was the last plan on it, and the roles on the plan and its apps. The roles stay, and the question says so, while the account has a schedule linked to any other runbook (switched off or not), since the identity is shared | Yes, through `ArmWriter` |

Rules it keeps: a plan belongs to one schedule; every app on the plan is listed; a schedule that
another runbook already runs is a blocker; a version 1 variable is a blocker (production moves in
phase 6); `ScalerState` is created once and never rewritten; role assignments have a fixed name per
identity, scope and role, so repeating the setup creates nothing twice.

The test jobs really scale the plan, so the review says so before the first test.

## Build order

See [../TODO.md](../TODO.md).
