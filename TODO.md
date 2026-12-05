# Build plan

Steps to build Azure Plan Scheduler. Rules and screens are in
[ui-draft/DESIGN.md](ui-draft/DESIGN.md); the release pipeline is in
[docs/RELEASE.md](docs/RELEASE.md).

- **(you)**: needs the repository or Azure owner.
- **[Azure]**: changes live resources. Preview first and confirm.

A phase is finished when its **Done when** line is true.

## Done already

- [x] Automation scaler running on the first account
- [x] Deployment script with preview for a second account
- [x] Design, mockup, release pipeline design
- [x] README, CLAUDE.md, ignore rules
- [x] Router scripts moved out of the repository
- [x] Mockup screens approved
- [x] Name chosen: `AzurePlanScheduler` (repository renamed)

## Phase 0: Decisions and housekeeping

- [x] Real resource names replaced with generic ones
- [x] First commit, after scanning for secrets and identifiers
- [x] First push approved
- [ ] **(you)** Confirm the router cron jobs are off
- [ ] **(you)** [Azure] Delete the router secret and its role assignments

**Done when:** the repository is on GitHub and the old router access is gone.

## Phase 1: Foundation

- [x] Create `AzurePlanScheduler.slnx` with `Scaler.Core`, `Scaler.Wpf`,
      `Scaler.Tests` (.NET 10)
- [x] Set up MVVM (CommunityToolkit.Mvvm) and dependency injection
- [x] Theme: `ng-material-kit` colors as resource dictionaries, light and dark
- [x] Main window with side menu and empty screens
- [x] Local settings storage: accounts, limits, monthly usage
- [x] Error handling and logging that never records tokens
- [x] `--smoke-test` argument
- [x] Add `.github/workflows/ci.yml` (not run yet: nothing pushed)
- [ ] **(you)** Repository settings: secret push protection (no pull request rule)

**Done when:** the empty app starts and `ci` passes.

## Phase 2: Sign-in and resource list (read-only)

- [ ] Check how to make each call: listing uses the Azure libraries; details,
      Automation and alerts use a small read-only REST client. Calls that change
      Azure are still to be checked
- [x] Sign in through the Azure CLI (`AzureCliCredential`), one tenant at a time;
      show how to sign in when a session is missing
- [x] First-start **Set up sign-in** screen: compare both methods, choose or skip
- [x] Optional registration: create it (preview, confirm), portal steps, or paste
      an existing client ID (creation run once against Azure and read back)
- [x] [Azure] Register the app in one test account
- [x] Browser sign-in with the client ID (two tenants; subscriptions, apps and
      databases then read with those sign-ins from a new process)
- [x] Sign-in chosen per tenant: Azure CLI or a registration of its own; add and
      remove tenants; saved sign-ins checked without a browser (one tenant on the
      CLI and one on a registration read together)
- [ ] **(you)** Add an account with the app's button (`az login` without a
      console). Sign-in ran from the app; the account had no subscription and the
      CLI's message was shown. An account with one is still to be tried
- [ ] **(you)** Later test: take a test account out of the CLI and add it back
      with the button
      1. Note the default: `az account show --query "{name:name,user:user.name}"`
      2. `az logout --username you@example.com` (an account that is not the
         default and has a subscription)
      3. Open **Sign-in method**: a tenant with a registration is still read, and
         its CLI tab asks for `az login`; one without a registration is gone
      4. **Add an account** and sign in as that account: the message names its
         subscription as added, and its card is back with the CLI available
      5. The default of step 1 has not changed
- [ ] **(you)** [Azure] Give the second tenant its own registration and sign in
- [ ] Try a single-tenant registration with a personal account; use that setting
      if it works
- [ ] Sign out of a registration (removing it deletes its record, but the cached
      tokens stay)
- [ ] Confirm the account type setting with a personal Microsoft account, and what
      consent other organizations require (a personal account signed in to its own
      tenant; no other organization tried)
- [x] List tenants and subscriptions
- [x] List App Service plans and apps
- [x] List SQL databases; mark DTU, vCore and elastic pool ones
- [x] List PostgreSQL and MySQL flexible servers (no real server to try it on)
- [x] Resources screen with subscription filter
- [x] Accounts screen: Automation account per subscription, disabled subscriptions

**Done when:** both accounts show their resources and nothing was changed.

## Phase 3: Details and checks (read-only)

- [x] App detail: overview and current settings
- [x] Database detail: current service level, DTU, maximum size, backups
- [x] Server detail: engine and state (no real server to try it on)
- [x] Read schedules, schedule links, runbooks and alerts
- [x] Access checks, other service principals with roles, and Free F1 blockers
- [x] Show secret expiry dates, as `verify.ps1` does (app screen, for other
      service principals with a role on the app or plan; matched on the live
      account)
- [x] Run history
- [x] Usage: job minutes per hosting subscription, all result pages, monthly totals
- [x] Compare with `verify.ps1` on the live account: resources, plan, app,
      Automation identity, runbook, schedules, links, 14 latest jobs, alert
      recipients, database and secret end date matched
- [ ] **(you)** Decide whether the app should also show what only `verify.ps1`
      lists: who changed the plan or app (activity log), Automation variables and
      source control, the alert's timing and action group name, secret start dates

**Done when:** the app's results match `verify.ps1` on the live account.

## Phase 4: Runbook version 2

- [x] Confirm which PowerShell runtime Azure Automation currently supports
      (7.2 is retired; target 7.6, see `DESIGN.md`)
- [x] [Azure] Create the PowerShell 7.6 runtime environment and a runbook through
      the API on the test account; confirm `Invoke-AzRestMethod` is available
      there (`automation-template/test-runtime.ps1`: PowerShell 7.6.9, Az 15.1.0,
      identity sign-in and `Invoke-AzRestMethod` worked)
- [x] [Azure] On the test account, move a runbook that has a schedule and a link
      from the 7.2 environment to 7.6 and check that the link keeps working
      (`automation-template/test-migration.ps1`: the schedule fired on 7.6.9 after
      the move)
- [x] [Azure] Run the scaler's own runbook on 7.6 against the test app before the
      production runbook moves (`Scale-Resources` on `second-automation`, no
      schedules: Down unchanged, Up to B1 with Always On, Down to F1; the F1
      blockers, a refused change and RestoreLater were not tried live)
- [ ] **(you)** [Azure] Later test, on the test account: give the test plan one
      F1 blocker at a time (a second app, a custom domain, a slot) and check that
      Down changes nothing and says why. Also a refused tier change and
      `RestoreLater`, which have only run against mocks
- [x] **(you)** Keep the test account for this and phase 5 (decided 2026-12-01).
      It holds the `PowerShell-7.6` environment, the `Test-Runtime` and
      `Test-Migration` runbooks and one finished schedule with its link. Remove
      them with `test-migration.ps1 -Stage Cleanup -Apply`, and the account with
      `test-runtime.ps1 -Remove -Apply`
      (It was deleted on 2026-12-02, once phase 5 ended; to try the runtime again,
      make a new one with `test-runtime.ps1`.)
- [x] **(you)** Decide whether to move the production runbook off the retired 7.2
      runtime now, as its own change, or with phase 6 (decided 2026-12-01: with
      phase 6; production keeps version 1 until then)
- [x] Define the `ScalerApps` format: `Schedule`, resource type, per-resource
      settings (`DESIGN.md`, `automation-template/apps.v2.example.json`;
      reviewed 2026-12-01: other-tier option per resource, version 1 not read)
- [x] Add the `Schedule` parameter (`runbook/Scale-Resources.ps1`)
- [x] Other-tier options: skip, restore later, always apply
- [x] Checks that block F1; never leave Always On off after a rejected change
      (blockers still to confirm against Azure on the test app)
- [x] Handle instance count
- [x] Save settings before a change; keep 10; never overwrite the good copy
      (`ScalerState` variable: a history of 10 per plan, and the RestoreLater copy,
      which an earlier unrestored copy is never replaced by; nothing changes if the
      settings cannot be saved)
- [x] Confirm the size limit of Automation variables (1,048,576 characters per
      value; the limit on variables per account was not found)
- [x] One result per resource in the job output
- [x] Tests for the decision logic (Pester 5, 70 pass on Windows PowerShell 5.1;
      not yet run on PowerShell 7 or in CI)
- [x] Update `deploy-rest.ps1` for the new format and schedule names (version 2
      file: runtime environment, `ScalerState`, `<schedule>-up/down` with `Schedule`;
      stops if a schedule is linked to another runbook; previewed on the test
      account, version 1 path unchanged, not applied)

**Done when:** tests pass and a test job works on a test resource. (True since
2026-12-01 for the clear case; production still runs version 1.)

## Phase 5: Setup wizard, first deployment

- [x] Setup service in `Scaler.Core` (no screens yet): `SetupStateReader` reads what
      exists, `SetupPlanner` makes the change list and blockers, `SetupApplier`
      writes a confirmed plan, runs the test jobs and creates the schedules
      (`ArmWriter` is the only way the app writes to Azure Resource Manager)
- [x] Wizard screens: app and Automation account, schedule, review, apply and test
      (opened from **Set up** on a Resources row; the four steps work against fakes
      and the smoke test builds them; not yet seen or run against Azure by you)
- [x] Check permission to assign roles (Azure's permissions call; a plan whose roles
      cannot be assigned is blocked with who to ask)
- [x] Resources shows whether a plan is automated (from the `ScalerApps` variable of
      each account): **Set up** for a plan nobody lists, **Reconfigure** for one on a
      version 2 schedule (account and schedule locked, tiers and options editable),
      disabled with the reason for one on a version 1 list. A plan whose app list is
      written inside the runbook, as production's is, is not detected and shows as not
      automated; the setup still refuses it, because its schedules are linked to
      another runbook
- [x] Preview of every change, with cost notice (review step: change list, blockers,
      hours a week on the higher tier)
- [x] [Azure] Apply to the second account's test app (2026-12-02, through the wizard:
      the `fourth-app` test app, a new Automation account, roles, variables, runbook)
- [x] [Azure] Test scale up and scale down (both passed from the wizard)
- [x] [Azure] Enable the schedule (created through the wizard; switched off again
      afterwards, so it has not run on its own yet)
- [x] Check the first scheduled runs the next day (2026-12-02, on the `second-app` test
      app set up again through the wizard: the 07:00 run went F1 to B1 and the 21:00 run
      B1 to F1, both completed, each saved the settings before its change)
- [x] **(you)** Decide whether the test app stays scheduled: no. On 2026-12-02 the
      automation of both test apps was deleted (both Automation accounts, their four
      role assignments, and the `second-app` alert and action group). The apps and
      plans stay on F1

**Done when:** the test app scales on schedule, set up only through the app. (True
since 2026-12-02.)

## Phase 6: Manage from the app

- [x] Schedules: create, edit, enable, delete, add and move resources (**New
      schedule**, **Edit** and **Delete** on the Schedules page; **Enable** and
      **Disable** on a Resources row; moving is **Reconfigure** with another schedule,
      which switches off the one left without a plan; adding is **Set up** with an
      existing schedule). All run against Azure on a test app on 2026-12-02. That test
      found that a new schedule came out switched on although created off; fixed with a
      PATCH after each PUT and confirmed live. Not tried live: editing a schedule that
      is switched on
- [x] Block different schedules for apps on the same plan (a plan has one entry with every
      app on it; the setup refuses a plan on another schedule unless it is a move, lists
      every app on the plan, and the runbook refuses a plan twice and skips a plan with an
      app that is not listed; Resources flags an app that joined the plan later)
- [x] Schedule and alert limits per Automation account (set on **Usage and limits**; at
      the limit, **New schedule**, the wizard's "Create a schedule" and the alert's
      **Create** are off with the reason)
- [x] Manual scale up and down, restart and stop (buttons on an app's detail page:
      Restart, Stop or Start on any app; Scale up now and Scale down now on a plan a
      version 2 account schedules, with the runbook's blockers and the Always On
      put-back, off when the plan is already there. All pressed against a test app on
      2026-12-02: the writes and their order matched. A manual change is not written
      to the saved history. The page names the plan's schedule, and a plan that two
      accounts list is flagged and cannot be scaled)
- [ ] Plan and App Service settings, showing old and new values before saving (**Edit
      settings** on an app's page: tier, instances, Always On, HTTPS only, TLS, HTTP/2,
      session affinity, health check path, FTP access; only what differs is written,
      listed as old → new on the page before Save, with what the plan's schedule will
      make of a new tier and a box to use it during hours from then on, not yet run
      live. A first save ran against a test
      app (tier, Always On, health check path, TLS) and matched; whether an empty path
      clears the health check is to be seen live)
- [x] Backup alerts: edit, enable or disable, test (**Alerts** page: **Edit** (on or
      off, failures or all results, recipients), **Test email**, and **Create** for an
      account with the runbook and no alert, within the alert limit. Run against a test
      account on 2026-12-02: create, test email received, results changed with the rest
      of the condition kept, switched off. A new address must be verified with a
      one-time code, which the app shows. Changing recipients was not tried live)
- [x] Remove a resource: delete the roles the app granted (**Remove** on a Resources
      row: the plan leaves `ScalerApps`, the roles the app granted are deleted, and the
      schedule goes with its last plan; run against Azure on a test app on 2026-12-02.
      The Automation account, the plan's tier and its `ScalerState` entry stay. Since
      2026-12-03 the roles also stay while another runbook is scheduled in the
      account; the question for that case was checked on the production account on
      2026-12-03 and answered No, so the removal itself is covered by tests only)
- [ ] [Azure] Move the production account: new runbook and variable, new schedules,
      remove the old two (moved on 2026-12-03: set up with the app, both test jobs
      passed, old schedules switched off and new ones on. The site answered 503 for a
      few minutes after the two tests, run about a minute apart, then recovered. The
      old runbook and its switched-off schedules stay for rollback until one good week)
- [x] Check that only one set of schedules runs (read on 2026-12-04: the four
      scheduled runs since the move came from the new runbook, all completed with a
      tier change, and the old one ran no job)

**Done when:** production runs on version 2 for one full week without failures.

## Phase 7: Email per resource

- [ ] Confirm the role needed to send with a managed identity, and the price
      (price and documentation read on 2026-12-03, see "Email per resource" in
      `ui-draft/DESIGN.md`; the role still needs the live test below)
- [ ] [Azure] Live test on the test account, put off on 2026-12-03:
      1. Register the `Microsoft.Communication` provider in its subscription
      2. Create an Email Communication Service with the free Azure domain
      3. Create a Communication Services resource linked to that domain
      4. Create a custom role `Scaler Email Sender` and give it to the identity of
         the test Automation account on the Communication Services resource only:
         `CommunicationServices/Read` and `/Write`; add `EmailServices/write` only
         if sending is refused
      5. Add a temporary runbook `Test-Email`, send one email to an address the
         owner picks, then delete the runbook
- [ ] [Azure] Create the email service and sender domain in each tenant
- [ ] Runbook: success, failure and skipped; group by recipients
- [ ] Respect sending limits; an email error never fails the scaling
- [ ] Notification screens and test email
- [ ] Set backup alerts to failures only

**Done when:** each result type reaches its recipients.

## Phase 8: SQL databases, DTU only (optional per database)

**Postponed on 2026-12-03.** No current database would save anything: the only
DTU database is already on Basic, the lowest level, and the others use the free
offer, which is vCore. Take it up when a database on Standard or Premium exists,
or when another user of the app needs it. See "Free offer" in
`ui-draft/DESIGN.md`.

- [ ] **(you)** Provide a test database on S0 or higher
- [ ] Define and test a custom role that cannot delete databases
- [ ] Read available DTU levels and sizes from Azure
- [ ] Checks: used space, backup retention, never convert to or from vCore
- [ ] Runbook: change level, save and restore previous settings
- [ ] Earlier scale-down run, before the hour
- [ ] Database screen: switch off by default, saved settings, restore

**Done when:** a test database goes down and back to its previous settings.

## Phase 9: PostgreSQL and MySQL (optional per server)

- [ ] **(you)** Provide test servers
- [ ] Confirm charges while stopped, API calls, permissions and replica or high
      availability limits
- [ ] Runbook: check state, stop and start in the right order
- [ ] Earlier start run, without waiting inside a job
- [ ] Server screen: offline warning, apps that use the server

**Done when:** a test server stops and starts on schedule.

## Phase 10: Release

Can start after phase 3 to ship a read-only preview.

- [x] Add `.github/workflows/release.yml` (manual run on GitHub succeeded on
      2026-12-03 and the exe from it was tried; the attestation and the draft
      release only run for a tag)
- [x] **(you)** Create the `release` environment and tag rules, before the first
      tag (2026-12-03: required reviewer, self-review allowed, tag rules active on
      `v*`)
- [x] Pin actions to commit SHAs (2026-12-03; `ci` and a manual `release` run
      succeeded with them)
- [x] **(you)** Choose a license: MIT (`LICENSE`)
- [ ] Test the main exe on a Windows PC without .NET, and the small one on a PC
      with the .NET 10 Desktop Runtime
- [ ] User guide in the README, including how to verify a download (written on
      2026-12-03; the verify commands wait for the first release)
- [x] First release `v0.1.0` (published 2026-12-04: two exes and their hashes;
      GitHub holds a provenance attestation for both, from the tag's commit. No
      download has been verified yet)
- [ ] Decide on code signing

**Done when:** a downloaded release runs and its attestation verifies.

## At the end

- [ ] **(you)** Keep or delete the `AzurePlanScheduler-legacy` folder and
      `.local/original/`
- [ ] Retire `deploy.ps1` and Bicep, or update them for version 2
