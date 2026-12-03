using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Scaler.Core.Cloud;
using Scaler.Core.Setup;
using Scaler.Wpf.ViewModels;

namespace Scaler.Tests;

public sealed class ScheduleCreateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private static ScheduleEdit Edit() =>
        new([DayOfWeek.Monday, DayOfWeek.Friday], new TimeOnly(7, 0), new TimeOnly(21, 0), "America/Mexico_City", true);

    private static AutomationDetails Account(bool runbook = true, params string[] schedules) => new(
        new AutomationRef(Sample.First, new AutomationAccountInfo("sub-1", "rg", "auto")),
        "identity-1",
        [.. schedules.Select(n => new ScheduleInfo(n, true, "Week", 1, ["Monday"], null, null, "UTC"))],
        [],
        runbook ? [new RunbookInfo("Scale-Resources", "Published", "PowerShell", null)] : [],
        [], [], []);

    [Fact]
    public async Task Both_parts_are_created_switched_off_and_linked_with_their_direction_and_schedule()
    {
        var writer = new FakeWriter();

        await new ScheduleCreator(writer, () => Now).CreateAsync(Account(), "office", Edit());

        // Each part: create it, switch it off (Azure creates it on), then link it.
        Assert.Equal([HttpMethod.Put, HttpMethod.Patch, HttpMethod.Put, HttpMethod.Put, HttpMethod.Patch, HttpMethod.Put], writer.Writes.Select(w => w.Method));
        Assert.EndsWith("/schedules/office-up?api-version=2024-10-23", writer.Writes[0].Path);
        Assert.EndsWith("/schedules/office-up?api-version=2024-10-23", writer.Writes[1].Path);
        Assert.Contains("/jobSchedules/", writer.Writes[2].Path);
        Assert.EndsWith("/schedules/office-down?api-version=2024-10-23", writer.Writes[3].Path);
        // Even though the edit says on, a new schedule has no plan and is switched off.
        Assert.Equal("""{"properties":{"isEnabled":false}}""", writer.Writes[1].Body);
        Assert.Equal("""{"properties":{"isEnabled":false}}""", writer.Writes[4].Body);

        using var up = JsonDocument.Parse(writer.Writes[0].Body!);
        var schedule = up.RootElement.GetProperty("properties");
        Assert.Equal("2026-12-02T07:00:00-06:00", schedule.GetProperty("startTime").GetString());
        Assert.Equal(["Monday", "Friday"], schedule.GetProperty("advancedSchedule").GetProperty("weekDays").EnumerateArray().Select(d => d.GetString()));

        using var link = JsonDocument.Parse(writer.Writes[5].Body!);
        var properties = link.RootElement.GetProperty("properties");
        Assert.Equal("office-down", properties.GetProperty("schedule").GetProperty("name").GetString());
        Assert.Equal("Scale-Resources", properties.GetProperty("runbook").GetProperty("name").GetString());
        Assert.Equal("Down", properties.GetProperty("parameters").GetProperty("Direction").GetString());
        Assert.Equal("office", properties.GetProperty("parameters").GetProperty("Schedule").GetString());
    }

    [Theory]
    [InlineData("", "Name the schedule")]
    [InlineData("bad name", "letters, digits")]
    public void A_name_must_be_usable(string name, string problem) =>
        Assert.Contains(problem, ScheduleCreator.Problem(Account(), name, Edit()));

    [Fact]
    public void An_account_without_the_runbook_cannot_take_a_schedule_and_is_told_what_to_do()
    {
        var problem = ScheduleCreator.Problem(Account(runbook: false), "office", Edit());

        Assert.Contains("Set up an app", problem);
        Assert.False(ScheduleCreator.HasRunbook(Account(runbook: false)));
    }

    [Theory]
    [InlineData("Published", true)]
    // Published, with a newer draft saved in the portal's editor: jobs still run.
    [InlineData("Edit", true)]
    [InlineData("New", false)]
    public void A_runbook_counts_when_a_published_version_exists(string state, bool counts)
    {
        var account = Account() with { Runbooks = [new RunbookInfo("Scale-Resources", state, "PowerShell", null)] };

        Assert.Equal(counts, ScheduleCreator.HasRunbook(account));
    }

    [Fact]
    public async Task A_name_already_taken_in_the_account_is_refused_without_writing()
    {
        var writer = new FakeWriter();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ScheduleCreator(writer, () => Now).CreateAsync(Account(schedules: "office-down"), "OFFICE", Edit()));

        Assert.Empty(writer.Writes);
        Assert.Contains("office-down", ScheduleCreator.Problem(Account(schedules: "office-down"), "office", Edit()));
    }

    [Fact]
    public async Task A_schedule_with_no_plan_cannot_be_switched_on_by_the_switch_or_the_editor()
    {
        var parts = new[]
        {
            new ScheduleInfo("empty-up", false, "Week", 1, ["Monday"], null, null, "UTC"),
            new ScheduleInfo("empty-down", false, "Week", 1, ["Monday"], null, null, "UTC"),
        };
        var links = new[]
        {
            new ScheduleLink("l1", "empty-up", "Scale-Resources", new Dictionary<string, string>()),
            new ScheduleLink("l2", "empty-down", "Scale-Resources", new Dictionary<string, string>()),
        };
        var account = Account() with { Schedules = parts, Links = links };
        var writer = new FakeWriter();

        Assert.Equal(0, ScheduleStates.PlansOn(account, "empty"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ScheduleSwitch(writer).SetEnabledAsync(account, "empty", true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ScheduleEditor(writer).SaveAsync(account, "empty", Edit()));
        Assert.Empty(writer.Writes);
    }

    [Fact]
    public async Task An_empty_schedule_can_still_be_switched_off_or_edited_while_off()
    {
        var parts = new[]
        {
            new ScheduleInfo("empty-up", true, "Week", 1, ["Monday"], null, null, "UTC"),
            new ScheduleInfo("empty-down", true, "Week", 1, ["Monday"], null, null, "UTC"),
        };
        var links = new[]
        {
            new ScheduleLink("l1", "empty-up", "Scale-Resources", new Dictionary<string, string>()),
            new ScheduleLink("l2", "empty-down", "Scale-Resources", new Dictionary<string, string>()),
        };
        var account = Account() with { Schedules = parts, Links = links };
        var writer = new FakeWriter();

        await new ScheduleSwitch(writer).SetEnabledAsync(account, "empty", false);
        await new ScheduleEditor(writer, () => Now).SaveAsync(account, "empty", Edit() with { Enabled = false });

        Assert.Equal(6, writer.Writes.Count);
    }

    // ---- the screen

    private sealed class FakeCreator : IScheduleCreator
    {
        public List<(string Name, ScheduleEdit Edit)> Created { get; } = [];

        public Exception? Failure { get; set; }

        public Task CreateAsync(AutomationDetails account, string name, ScheduleEdit edit, CancellationToken cancellationToken = default)
        {
            Created.Add((name, edit));
            return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
        }
    }

    private static async Task<(ScheduleNewViewModel Model, FakeCreator Creator, App App, int[] Backs)> Rig(bool runbook = true)
    {
        var app = new App
        {
            ReadAutomation = r => r.Subscription == Sample.First
                ? Account(runbook)
                : new AutomationDetails(r, null, [], [], [], [], [], []),
        };
        await app.Inventory.RefreshAsync();
        await app.Automation.WhenIdleAsync();
        var creator = new FakeCreator();
        var backs = new[] { 0 };
        app.Navigator.BackRequested += (_, _) => backs[0]++;
        var model = new ScheduleNewViewModel(app.Automation, creator, app.Confirm, app.Navigator, NullLogger.Instance);
        return (model, creator, app, backs);
    }

    [Fact]
    public async Task Only_accounts_with_the_runbook_are_offered_and_the_others_are_mentioned()
    {
        var (model, _, _, _) = await Rig();

        Assert.Single(model.Accounts);
        Assert.StartsWith("auto", model.Accounts[0].Label);
        Assert.Same(model.Accounts[0], model.SelectedAccount);
        Assert.True(model.HasNote);
        Assert.Contains("do not have the app's runbook", model.Note);
        Assert.Equal(["Mon", "Tue", "Wed", "Thu", "Fri"], model.Days.Where(d => d.IsSelected).Select(d => d.Label));
    }

    [Fact]
    public async Task With_no_account_that_has_the_runbook_the_screen_says_what_to_do_first()
    {
        var (model, _, _, _) = await Rig(runbook: false);

        Assert.Empty(model.Accounts);
        Assert.Null(model.SelectedAccount);
        Assert.False(model.CanSave);
        Assert.Contains("Set up an app first", model.Note);
        Assert.Equal("No account can take a schedule yet.", model.Check(out _));
    }

    [Fact]
    public async Task Creating_asks_first_names_the_parts_and_says_it_starts_off()
    {
        var (model, creator, app, backs) = await Rig();
        model.Name = "office";
        app.Confirm.Answer = false;

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Empty(creator.Created);
        var asked = Assert.Single(app.Confirm.Asked);
        Assert.Contains("office-up and office-down", asked);
        Assert.Contains("switched off", asked);

        app.Confirm.Answer = true;
        await model.SaveCommand.ExecuteAsync(null);

        var created = Assert.Single(creator.Created);
        Assert.Equal("office", created.Name);
        Assert.False(created.Edit.Enabled);
        Assert.Equal(new TimeOnly(7, 0), created.Edit.UpTime);
        Assert.Equal(1, backs[0]);
    }

    [Fact]
    public async Task A_bad_value_or_a_refused_write_stays_on_the_screen_with_the_reason()
    {
        var (model, creator, app, backs) = await Rig();
        model.UpTime = "7am";

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Contains("hours and minutes", model.Problem);
        Assert.Empty(app.Confirm.Asked);

        model.UpTime = "07:00";
        app.Confirm.Answer = true;
        creator.Failure = new ArmRequestException(403, "AuthorizationFailed", "no");
        await model.SaveCommand.ExecuteAsync(null);

        Assert.Contains("AuthorizationFailed", model.Problem);
        Assert.Equal(0, backs[0]);
        Assert.True(model.CanSave);
    }

    [Fact]
    public async Task A_combo_box_that_clears_its_choice_keeps_the_account()
    {
        var (model, _, _, _) = await Rig();
        var chosen = model.SelectedAccount;

        model.SelectedAccount = null;

        Assert.Same(chosen, model.SelectedAccount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_schedules_page_offers_new_schedule_only_when_an_account_has_the_runbook(bool runbook)
    {
        var app = new App
        {
            ReadAutomation = r => r.Subscription == Sample.First
                ? Account(runbook)
                : new AutomationDetails(r, null, [], [], [], [], [], []),
        };
        var model = new SchedulesViewModel(app.Inventory, app.Automation, app.Navigator, null, app.Confirm, null, new FakeCreator());
        Assert.False(model.HasToolbarCommand);

        await app.Inventory.RefreshAsync();
        await app.Automation.WhenIdleAsync();

        Assert.Equal(runbook, model.HasToolbarCommand);
        Assert.Equal(runbook ? "New schedule" : "", model.ToolbarText);
        Assert.NotNull(model.NewSchedule());
    }

    [Fact]
    public async Task The_button_goes_away_again_when_the_last_runbook_is_gone()
    {
        var hasRunbook = true;
        var app = new App
        {
            ReadAutomation = r => r.Subscription == Sample.First
                ? Account(hasRunbook)
                : new AutomationDetails(r, null, [], [], [], [], [], []),
        };
        var model = new SchedulesViewModel(app.Inventory, app.Automation, app.Navigator, null, app.Confirm, null, new FakeCreator());
        await app.Inventory.RefreshAsync();
        await app.Automation.WhenIdleAsync();
        Assert.True(model.HasToolbarCommand);

        hasRunbook = false;
        await app.Automation.RefreshAsync();

        Assert.False(model.HasToolbarCommand);
    }
}
