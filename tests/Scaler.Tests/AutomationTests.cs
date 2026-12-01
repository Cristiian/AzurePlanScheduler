using Microsoft.Extensions.Logging.Abstractions;
using Scaler.Core.Cloud;
using Scaler.Core.Settings;
using Scaler.Wpf.ViewModels;
using static Scaler.Tests.Sample;

namespace Scaler.Tests;

public sealed class AutomationTests
{
    private const string Root = "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Automation/automationAccounts/auto";
    private const string Insights = "/subscriptions/sub-1/providers/Microsoft.Insights";

    private static readonly AutomationRef Account = new(First, new AutomationAccountInfo("sub-1", "rg", "auto"));

    // The shapes follow Azure's answers.
    private static FakeArm Azure() => new FakeArm()
        .Answer(Root, """{"identity":{"principalId":"identity-1"}}""")
        .Answer($"{Root}/schedules", """
            {"value":[
              {"name":"week-up","properties":{"isEnabled":true,"frequency":"Week","interval":1,
                "advancedSchedule":{"weekDays":["Monday","Friday"]},
                "startTime":"2026-06-08T07:00:00-06:00","nextRun":"2026-12-01T07:00:00-06:00","timeZone":"America/Mexico_City"}},
              {"name":"week-down","properties":{"isEnabled":false,"frequency":"Week","interval":1,
                "startTime":"2026-06-08T21:00:00-06:00","nextRun":null,"timeZone":"America/Mexico_City"}}
            ]}
            """)
        .Answer($"{Root}/runbooks", """{"value":[{"name":"Scale","properties":{"state":"Published","runbookType":"PowerShell72"}}]}""")
        .Answer($"{Root}/jobSchedules", """
            {"value":[{"properties":{"jobScheduleId":"link-1","parameters":null,"schedule":{"name":"week-up"},"runbook":{"name":"Scale"}}}]}
            """)
        .Answer($"{Root}/jobSchedules/link-1", """
            {"properties":{"jobScheduleId":"link-1","parameters":{"Direction":"\"Up\""},"schedule":{"name":"week-up"},"runbook":{"name":"Scale"}}}
            """)
        .Answer($"{Root}/jobs", """
            {"value":[{"properties":{"jobId":"job-1","status":"Completed","runbook":{"name":"Scale"},
              "creationTime":"2026-11-30T13:00:00+00:00","startTime":"2026-11-30T13:00:10+00:00","endTime":"2026-11-30T13:01:40+00:00"}}]}
            """)
        .Answer($"{Root}/jobs/job-1", """
            {"properties":{"jobId":"job-1","status":"Completed","runbook":{"name":"Scale"},"parameters":{"Direction":"\"Up\""}}}
            """)
        .Answer($"{Insights}/actionGroups", """
            {"value":[{"id":"/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Insights/actionGroups/mail",
              "properties":{"emailReceivers":[{"emailAddress":"you@example.com"}]}}]}
            """)
        .Answer($"{Insights}/metricAlerts", $$$$"""
            {"value":[
              {"name":"jobs","properties":{"enabled":true,"scopes":["{{{{Root.ToUpperInvariant()}}}}"],
                "criteria":{"allOf":[{"dimensions":[{"name":"Runbook","values":["*"]},{"name":"Status","values":["Failed"]}]}]},
                "actions":[{"actionGroupId":"/subscriptions/sub-1/resourceGroups/RG/providers/microsoft.insights/actiongroups/mail"}]}},
              {"name":"unrelated","properties":{"enabled":true,"scopes":["/subscriptions/sub-1"]}}
            ]}
            """);

    private static Task<AutomationDetails> ReadAsync(FakeArm arm) =>
        new AutomationReader(arm, NullLogger<AutomationReader>.Instance).ReadAsync(Account);

    [Fact]
    public async Task An_account_is_read_with_its_links_jobs_and_alerts()
    {
        var details = await ReadAsync(Azure());

        Assert.Empty(details.Problems);
        Assert.True(details.JobsRead);
        Assert.Equal("identity-1", details.PrincipalId);
        Assert.Equal(TimeSpan.FromHours(7), details.Schedules[0].TimeOfDay);
        Assert.Equal(TimeSpan.FromHours(21), details.Schedules[1].TimeOfDay);
        Assert.Equal("Up", Assert.Single(details.Links).Parameters["Direction"]);
        Assert.Equal("Up", Assert.Single(details.Jobs).Parameters["direction"]);
        var alert = Assert.Single(details.Alerts);
        Assert.Equal("jobs", alert.Name);
        Assert.Equal(["Failed"], alert.Statuses);
        Assert.Equal(["you@example.com"], alert.Recipients);
    }

    [Fact]
    public async Task A_part_that_cannot_be_read_is_named_and_the_rest_is_kept()
    {
        var arm = Azure().Fail($"{Root}/jobs", new ArmRequestException(403, "AuthorizationFailed", "no"));

        var details = await ReadAsync(arm);

        Assert.False(details.JobsRead);
        Assert.Empty(details.Jobs);
        Assert.Equal(2, details.Schedules.Count);
        Assert.Contains("jobs could not be read: no permission.", Assert.Single(details.Problems));
    }

    [Fact]
    public void Up_and_down_schedules_make_one()
    {
        static ScheduleInfo Named(string name) => new(name, true, "Week", 1, [], null, null, "");

        var groups = ScheduleGroup.From(
            [Named("week-up"), Named("Week-Down"), Named("nightly"), Named("-up"), Named("solo-down")]);

        Assert.Equal(["-up", "nightly", "solo", "week"], groups.Select(g => g.Name));
        var week = groups[^1];
        Assert.Equal("week-up", week.Up!.Name);
        Assert.Equal("Week-Down", week.Down!.Name);
        Assert.Null(groups[2].Up);
        Assert.NotNull(groups[1].Single);
    }

    [Fact]
    public void Job_minutes_count_finished_jobs_of_the_month()
    {
        static JobInfo Job(string start, string? end) => new(
            "j", "Scale", "Completed", default,
            DateTimeOffset.Parse(start), end is null ? null : DateTimeOffset.Parse(end),
            new Dictionary<string, string>());

        var usage = JobUsage.ForMonth(
            [
                Job("2026-11-01T00:00:00Z", "2026-11-01T00:01:00Z"),
                Job("2026-11-30T23:59:00Z", "2026-12-01T00:01:00Z"),
                // The evening of 30 November in UTC-6 is already December in UTC.
                Job("2026-11-30T21:00:00-06:00", "2026-11-30T21:05:00-06:00"),
                Job("2026-11-10T00:00:00Z", null),
                Job("2026-10-31T23:00:00Z", "2026-10-31T23:30:00Z"),
            ],
            2026, 11);

        Assert.Equal(3, usage.Minutes, 3);
        Assert.Equal(2, usage.Runs);
        Assert.Equal(90, usage.AverageSeconds, 3);
    }

    [Fact]
    public async Task Accounts_are_read_after_the_resources()
    {
        var app = new App();

        await app.LoadAsync();

        Assert.Equal(["automation-sub-1", "automation-sub-2"], app.Automation.Accounts.Select(a => a.Reference.Account.Name));
        Assert.NotNull(app.Automation.LastRefresh);
        Assert.False(app.Automation.IsLoading);
    }

    private static AutomationDetails WithSchedules(AutomationRef reference) => new(
        reference,
        "identity",
        [
            new("week-up", true, "Week", 1, ["Monday"], null, new DateTimeOffset(2026, 12, 7, 7, 0, 0, TimeSpan.FromHours(-6)), "Zone"),
            new("week-down", false, "Week", 1, ["Monday"], null, null, "Zone"),
        ],
        [new("1", "week-up", "Scale", new Dictionary<string, string> { ["Direction"] = "Up" })],
        [],
        [
            new("j", "Scale", "Completed", default,
                new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 11, 2, 0, 3, 0, TimeSpan.Zero),
                new Dictionary<string, string>()),
        ],
        [new("jobs", false, ["*"], [], [])],
        []);

    [Fact]
    public async Task Schedules_are_shown_as_pairs_with_what_each_part_runs()
    {
        var app = new App { ReadAutomation = WithSchedules };
        app.Source.Answer = new SubscriptionList(true, [First]);
        var model = new SchedulesViewModel(app.Inventory, app.Automation);

        await app.LoadAsync();

        var section = Assert.Single(model.Sections);
        Assert.Equal("week", section.Title);
        Assert.Contains(new Fact("Scale up at", "07:00"), section.Facts);
        Assert.Contains(new Fact("Next scale up", "Mon 7 Dec 07:00"), section.Facts);
        Assert.Contains(new Fact("Next scale down", "None"), section.Facts);
        Assert.Equal(new Check("week-up", "Enabled, runs Scale, Direction Up", CheckState.Ok), section.Checks[0]);
        Assert.Equal(new Check("week-down", "Disabled, no runbook linked", CheckState.Attention), section.Checks[1]);
        Assert.False(model.IsLoading);
    }

    [Fact]
    public async Task A_schedule_running_an_unpublished_runbook_needs_attention()
    {
        var app = new App
        {
            ReadAutomation = r => WithSchedules(r) with { Runbooks = [new("scale", "New", "PowerShell72", null)] },
        };
        app.Source.Answer = new SubscriptionList(true, [First]);
        var model = new SchedulesViewModel(app.Inventory, app.Automation);

        await app.LoadAsync();

        var check = model.Sections[0].Checks[0];
        Assert.Equal(CheckState.Attention, check.State);
        Assert.EndsWith("scale is in state New", check.Result);
    }

    [Fact]
    public async Task Alerts_say_when_nobody_is_notified()
    {
        var app = new App { ReadAutomation = WithSchedules };
        app.Source.Answer = new SubscriptionList(true, [First]);
        var model = new AlertsViewModel(app.Inventory, app.Automation);

        await app.LoadAsync();

        var section = Assert.Single(model.Sections);
        Assert.Contains(new Fact("Job results", "All results"), section.Facts);
        Assert.Contains(new Fact("Runbooks", "All runbooks"), section.Facts);
        Assert.Equal(
            [CheckState.Attention, CheckState.Attention],
            section.Checks.Select(c => c.State));
    }

    [Fact]
    public async Task Screens_explain_an_empty_result()
    {
        var app = new App { Read = s => Task.FromResult(SubscriptionInventory.Failed(s, "x")) };
        var model = new SchedulesViewModel(app.Inventory, app.Automation);

        await app.LoadAsync();

        Assert.Empty(model.Sections);
        Assert.Contains("No Automation account", model.EmptyText);
    }

    private static UsageViewModel Usage(App app) => new(
        app.Inventory, app.Automation, app.Settings, new FixedClock(new(2026, 11, 30, 18, 0, 0, TimeSpan.Zero)));

    [Fact]
    public async Task Usage_is_totalled_kept_and_compared_with_the_limits()
    {
        var app = new App { ReadAutomation = WithSchedules };
        app.Source.Answer = new SubscriptionList(true, [First]);
        app.Settings.Update(s => s.RecordUsage(new MonthlyUsage("sub-1", 2026, 10, 18.4)));
        var model = Usage(app);

        await app.LoadAsync();

        var card = Assert.Single(model.Cards);
        Assert.Equal(3, card.Minutes, 3);
        Assert.StartsWith("3 of 500 free job minutes · 1 run", card.Summary);
        Assert.Equal(CheckState.Ok, card.StateKind);
        Assert.Contains("Oct 2026: 18.4 min", card.History);
        Assert.Contains(app.Settings.Current.Usage, u => u is { Month: 11, JobMinutes: 3 });
        var limits = Assert.Single(card.Limits);
        Assert.Equal((1, 1, "Available"), (limits.SchedulesUsed, limits.AlertsUsed, limits.ScheduleState));
    }

    [Fact]
    public async Task A_changed_limit_is_kept_within_range_and_saved()
    {
        var app = new App { ReadAutomation = WithSchedules };
        app.Source.Answer = new SubscriptionList(true, [First]);
        var model = Usage(app);
        await app.LoadAsync();
        var row = model.Cards[0].Limits[0];

        row.MaxSchedules = 1;
        row.MaxAlerts = -5;

        Assert.Equal("Limit reached", row.ScheduleState);
        Assert.Equal(0, row.MaxAlerts);
        var saved = Assert.Single(app.Settings.Current.Limits);
        Assert.Equal((1, 0), (saved.MaxSchedules, saved.MaxAlerts));
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData(1.5, 3)]
    [InlineData(20.2, 20.2)]
    public async Task Last_month_is_kept_unless_a_larger_total_was_saved(double? saved, double expected)
    {
        var app = new App { ReadAutomation = WithSchedules };
        app.Source.Answer = new SubscriptionList(true, [First]);
        if (saved is { } minutes)
        {
            app.Settings.Update(s => s.RecordUsage(new MonthlyUsage("sub-1", 2026, 11, minutes)));
        }

        // The job is from November and it is now December.
        var model = new UsageViewModel(
            app.Inventory, app.Automation, app.Settings, new FixedClock(new(2026, 12, 1, 4, 0, 0, TimeSpan.Zero)));
        await app.LoadAsync();

        var november = Assert.Single(app.Settings.Current.Usage, u => u.Month == 11);
        Assert.Equal(expected, november.JobMinutes);
        Assert.Contains("Nov 2026", model.Cards[0].History);
    }

    [Fact]
    public async Task An_incomplete_history_does_not_replace_a_saved_total()
    {
        var app = new App { ReadAutomation = r => WithSchedules(r) with { JobsRead = false, Jobs = [] } };
        app.Source.Answer = new SubscriptionList(true, [First]);
        app.Settings.Update(s => s.RecordUsage(new MonthlyUsage("sub-1", 2026, 11, 20.2)));
        var model = Usage(app);

        await app.LoadAsync();

        Assert.Equal(20.2, Assert.Single(app.Settings.Current.Usage).JobMinutes);
        Assert.Equal(CheckState.Attention, model.Cards[0].StateKind);
    }
}
