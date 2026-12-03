using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Scaler.Core.Cloud;
using Scaler.Core.Setup;
using Scaler.Wpf.ViewModels;

namespace Scaler.Tests;

public sealed class ScheduleEditTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private static ScheduleInfo Part(string name, bool enabled, int hour, params string[] days) =>
        new(name, enabled, "Week", 1, days, null, new DateTimeOffset(2026, 12, 2, hour, 0, 0, TimeSpan.FromHours(-6)), "America/Mexico_City");

    private static ScheduleLink Link(string schedule, string runbook = "Scale-Resources") =>
        new("l-" + schedule, schedule, runbook, new Dictionary<string, string>());

    private static AutomationDetails Account(bool enabled = true, string runbook = "Scale-Resources") => new(
        new AutomationRef(Sample.First, new AutomationAccountInfo("sub-1", "rg", "auto")),
        "identity-1",
        [Part("office-up", enabled, 9, "Monday", "Friday"), Part("office-down", enabled, 18, "Monday", "Friday")],
        [Link("office-up", runbook), Link("office-down", runbook)],
        [], [], [], [])
    {
        Managed =
        [
            new ManagedPlan(
                "sub-1/rg/plan", "office", 2,
                new PlanEntry("office", "Skip", "sub-1", "rg", "plan", [new SiteEntry("app-a"), new SiteEntry("app-b")], new TierEntry("B1", "Basic"), new TierEntry("F1", "Free"))),
        ],
    };

    private static ScheduleEdit Edit(bool enabled = true) =>
        new([DayOfWeek.Monday, DayOfWeek.Wednesday], new TimeOnly(8, 30), new TimeOnly(19, 0), "America/Mexico_City", enabled);

    // ---- the editor

    [Fact]
    public async Task Both_parts_are_written_with_the_new_days_times_zone_and_state()
    {
        var writer = new FakeWriter();

        await new ScheduleEditor(writer, () => Now).SaveAsync(Account(), "office", Edit());

        // Each part is replaced and then switched: replacing keeps the old on/off state.
        Assert.Equal([HttpMethod.Put, HttpMethod.Patch, HttpMethod.Put, HttpMethod.Patch], writer.Writes.Select(w => w.Method));
        Assert.EndsWith("/schedules/office-up?api-version=2024-10-23", writer.Writes[0].Path);
        Assert.EndsWith("/schedules/office-down?api-version=2024-10-23", writer.Writes[2].Path);
        Assert.Equal("""{"properties":{"isEnabled":true}}""", writer.Writes[1].Body);

        using var up = JsonDocument.Parse(writer.Writes[0].Body!);
        var properties = up.RootElement.GetProperty("properties");
        Assert.Equal("Week", properties.GetProperty("frequency").GetString());
        Assert.Equal(1, properties.GetProperty("interval").GetInt32());
        Assert.Equal("America/Mexico_City", properties.GetProperty("timeZone").GetString());
        Assert.False(properties.TryGetProperty("isEnabled", out _));
        Assert.Equal(["Monday", "Wednesday"], properties.GetProperty("advancedSchedule").GetProperty("weekDays").EnumerateArray().Select(d => d.GetString()));
        // 12:00 UTC is 06:00 in Mexico City, so 08:30 is later today.
        Assert.Equal("2026-12-02T08:30:00-06:00", properties.GetProperty("startTime").GetString());
        using var down = JsonDocument.Parse(writer.Writes[2].Body!);
        Assert.Equal("2026-12-02T19:00:00-06:00", down.RootElement.GetProperty("properties").GetProperty("startTime").GetString());
    }

    [Fact]
    public async Task Switching_off_writes_isEnabled_false()
    {
        var writer = new FakeWriter();

        await new ScheduleEditor(writer, () => Now).SaveAsync(Account(), "office", Edit(enabled: false));

        Assert.All(writer.Writes.Where(w => w.Method == HttpMethod.Patch), w => Assert.Equal("""{"properties":{"isEnabled":false}}""", w.Body));
        Assert.Equal(2, writer.Writes.Count(w => w.Method == HttpMethod.Patch));
    }

    [Fact]
    public async Task A_schedule_of_another_runbook_or_an_incomplete_one_is_not_edited()
    {
        var writer = new FakeWriter();
        var editor = new ScheduleEditor(writer, () => Now);

        await Assert.ThrowsAsync<InvalidOperationException>(() => editor.SaveAsync(Account(runbook: "Scale-AppServicePlan"), "office", Edit()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => editor.SaveAsync(Account(), "missing", Edit()));

        Assert.Empty(writer.Writes);
    }

    [Theory]
    [InlineData(0, "07:00", "21:00", "America/Mexico_City", "at least one day")]
    [InlineData(1, "07:00", "07:00", "America/Mexico_City", "same time")]
    [InlineData(1, "07:00", "21:00", "Nowhere/Land", "time zone")]
    public void Edits_that_make_no_sense_are_refused(int days, string up, string down, string zone, string problem)
    {
        SetupViewModel.TryTime(up, out var upTime);
        SetupViewModel.TryTime(down, out var downTime);
        var edit = new ScheduleEdit(days == 0 ? [] : [DayOfWeek.Monday], upTime, downTime, zone, true);

        Assert.Contains(problem, ScheduleEditor.Problem(edit));
    }

    // ---- the screen

    private sealed class FakeEditor : IScheduleEditor
    {
        public List<(string Schedule, ScheduleEdit Edit)> Saved { get; } = [];

        public Exception? Failure { get; set; }

        public Task SaveAsync(AutomationDetails account, string schedule, ScheduleEdit edit, CancellationToken cancellationToken = default)
        {
            Saved.Add((schedule, edit));
            return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
        }
    }

    private static (ScheduleEditViewModel Model, FakeEditor Editor, App App, int[] Backs) Rig(AutomationDetails? account = null)
    {
        var app = new App();
        var editor = new FakeEditor();
        var backs = new[] { 0 };
        app.Navigator.BackRequested += (_, _) => backs[0]++;
        var model = new ScheduleEditViewModel(account ?? Account(), "office", editor, app.Automation, app.Confirm, app.Navigator, NullLogger.Instance);
        return (model, editor, app, backs);
    }

    [Fact]
    public void The_screen_starts_from_what_the_schedule_has()
    {
        var (model, _, _, _) = Rig();

        Assert.Equal("Edit office", model.Title);
        Assert.Equal(["Mon", "Fri"], model.Days.Where(d => d.IsSelected).Select(d => d.Label));
        Assert.Equal("09:00", model.UpTime);
        Assert.Equal("18:00", model.DownTime);
        Assert.Equal("America/Mexico_City", model.TimeZone);
        Assert.True(model.Enabled);
        Assert.Equal(["plan (app-a, app-b)"], model.Plans);
        Assert.Null(model.Check(out var edit));
        Assert.Equal(new TimeOnly(9, 0), edit!.UpTime);
    }

    [Fact]
    public void A_schedule_that_is_off_starts_switched_off()
    {
        var (model, _, _, _) = Rig(Account(enabled: false));

        Assert.False(model.Enabled);
    }

    [Fact]
    public async Task Saving_asks_first_and_names_every_plan_then_writes_and_goes_back()
    {
        var (model, editor, app, backs) = Rig();
        model.UpTime = "08:30";
        model.DownTime = "19:00";
        app.Confirm.Answer = false;

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Empty(editor.Saved);
        var asked = Assert.Single(app.Confirm.Asked);
        Assert.Contains("plan (app-a, app-b)", asked);
        Assert.Contains("08:30", asked);
        Assert.Equal(0, backs[0]);

        app.Confirm.Answer = true;
        await model.SaveCommand.ExecuteAsync(null);

        var saved = Assert.Single(editor.Saved);
        Assert.Equal("office", saved.Schedule);
        Assert.Equal(new TimeOnly(8, 30), saved.Edit.UpTime);
        Assert.Equal(1, backs[0]);
    }

    [Fact]
    public async Task Switching_a_running_schedule_off_warns_that_the_plans_stay_where_they_are()
    {
        var (model, _, app, _) = Rig();
        model.Enabled = false;
        app.Confirm.Answer = false;

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Contains("stay", app.Confirm.Asked.Single().Replace("leaves the plans on the tier they have now", "stay"));
        Assert.Contains("nothing scales them back down", app.Confirm.Asked.Single());
    }

    [Fact]
    public async Task A_bad_value_is_shown_and_nothing_is_asked_or_written()
    {
        var (model, editor, app, backs) = Rig();
        model.UpTime = "7am";

        await model.SaveCommand.ExecuteAsync(null);

        Assert.True(model.HasProblem);
        Assert.Contains("hours and minutes", model.Problem);
        Assert.Empty(app.Confirm.Asked);
        Assert.Empty(editor.Saved);
        Assert.Equal(0, backs[0]);
    }

    [Fact]
    public async Task A_refused_write_stays_on_the_screen_with_the_reason()
    {
        var (model, editor, app, backs) = Rig();
        app.Confirm.Answer = true;
        editor.Failure = new ArmRequestException(403, "AuthorizationFailed", "no");

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Contains("AuthorizationFailed", model.Problem);
        Assert.Equal(0, backs[0]);
        Assert.True(model.CanSave);
    }

    // ---- the Schedules page

    [Fact]
    public async Task Only_a_complete_schedule_of_the_version_2_runbook_has_an_edit_button()
    {
        foreach (var (runbook, edits) in new[] { ("Scale-Resources", true), ("Scale-AppServicePlan", false) })
        {
            var app = new App { ReadAutomation = r => r.Subscription == Sample.First ? Account(runbook: runbook) : new AutomationDetails(r, null, [], [], [], [], [], []) };
            var model = new SchedulesViewModel(app.Inventory, app.Automation, app.Navigator, new FakeEditor(), app.Confirm);
            await app.Inventory.RefreshAsync();
            await app.Automation.WhenIdleAsync();

            var card = model.Sections.Single(s => s.Title == "office");

            Assert.Equal(edits, card.HasCommand);
            Assert.Equal("Edit", card.CommandText);
        }
    }

    [Fact]
    public async Task The_card_lists_the_plans_on_the_schedule()
    {
        var app = new App { ReadAutomation = r => r.Subscription == Sample.First ? Account() : new AutomationDetails(r, null, [], [], [], [], [], []) };
        var model = new SchedulesViewModel(app.Inventory, app.Automation);
        await app.Inventory.RefreshAsync();
        await app.Automation.WhenIdleAsync();

        var card = model.Sections.Single(s => s.Title == "office");

        Assert.Contains(card.Facts, f => f.Label == "Plans and apps on it" && f.Value == "plan (app-a, app-b)");
        Assert.False(card.HasCommand);
    }
}
