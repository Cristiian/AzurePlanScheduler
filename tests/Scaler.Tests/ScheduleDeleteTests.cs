using Scaler.Core.Cloud;
using Scaler.Core.Setup;
using Scaler.Wpf.ViewModels;

namespace Scaler.Tests;

public sealed class ScheduleDeleteTests
{
    private static ScheduleInfo Part(string name) =>
        new(name, false, "Week", 1, ["Monday"], null, null, "America/Mexico_City");

    private static ScheduleLink Link(string schedule, string runbook = "Scale-Resources") =>
        new("link-" + schedule, schedule, runbook, new Dictionary<string, string>());

    private static AutomationDetails Account(bool withPlan = false, string runbook = "Scale-Resources", bool oneLink = false)
    {
        var entry = new PlanEntry("empty", "Skip", "sub-1", "rg", "plan", [new SiteEntry("app")], new TierEntry("B1", "Basic"), new TierEntry("F1", "Free"));
        return new AutomationDetails(
            new AutomationRef(Sample.First, new AutomationAccountInfo("sub-1", "rg", "auto")),
            "identity-1",
            [Part("empty-up"), Part("empty-down"), Part("other-up")],
            oneLink ? [Link("empty-up", runbook)] : [Link("empty-up", runbook), Link("empty-down", runbook), Link("other-up", "Scale-AppServicePlan")],
            [new RunbookInfo("Scale-Resources", "Published", "PowerShell", null)], [], [], [])
        {
            Managed = withPlan ? [new ManagedPlan(entry.Key, "empty", 2, entry)] : [],
        };
    }

    [Fact]
    public void A_schedule_with_no_plan_and_only_this_runbook_can_go()
    {
        Assert.Null(ScheduleDeleter.Problem(Account(), "empty"));
    }

    [Fact]
    public void A_schedule_with_a_plan_cannot_go_and_the_reason_says_to_move_or_remove_it()
    {
        var problem = ScheduleDeleter.Problem(Account(withPlan: true), "empty");

        Assert.Contains("1 plan is still", problem);
        Assert.Contains("Move or remove", problem);
    }

    [Fact]
    public void A_schedule_that_runs_another_runbook_or_is_not_there_is_not_the_apps_to_delete()
    {
        Assert.Contains("Scale-AppServicePlan", ScheduleDeleter.Problem(Account(runbook: "Scale-AppServicePlan"), "empty"));
        Assert.Contains("not in", ScheduleDeleter.Problem(Account(), "missing"));
        Assert.Contains("not in", ScheduleDeleter.Problem(Account(), ""));
    }

    [Fact]
    public async Task The_links_go_first_then_both_parts_and_nothing_else()
    {
        var writer = new FakeWriter();

        await new ScheduleDeleter(writer).DeleteAsync(Account(), "empty");

        Assert.All(writer.Writes, w => Assert.Equal(HttpMethod.Delete, w.Method));
        Assert.Equal(
            ["/jobSchedules/link-empty-up", "/jobSchedules/link-empty-down", "/schedules/empty-up", "/schedules/empty-down"],
            writer.Writes.Select(w => Tail(w.Path)));
        Assert.DoesNotContain(writer.Writes, w => w.Path.Contains("other-up"));
    }

    private static string Tail(string path)
    {
        var clean = path.Split('?')[0];
        var link = clean.LastIndexOf("/jobSchedules/", StringComparison.Ordinal);
        return link >= 0 ? clean[link..] : clean[clean.LastIndexOf("/schedules/", StringComparison.Ordinal)..];
    }

    [Fact]
    public async Task Something_already_gone_is_fine_and_another_refusal_stops_there()
    {
        var gone = new FakeWriter().Fail("link-empty-up", new ArmRequestException(404, "NotFound", "gone"));
        await new ScheduleDeleter(gone).DeleteAsync(Account(), "empty");
        Assert.Equal(4, gone.Writes.Count);

        var refused = new FakeWriter().Fail("link-empty-down", new ArmRequestException(403, "AuthorizationFailed", "no"));
        await Assert.ThrowsAsync<ArmRequestException>(() => new ScheduleDeleter(refused).DeleteAsync(Account(), "empty"));
        Assert.DoesNotContain(refused.Writes, w => w.Path.Contains("/schedules/empty-up"));
    }

    [Fact]
    public async Task A_schedule_with_a_plan_is_refused_without_writing()
    {
        var writer = new FakeWriter();

        await Assert.ThrowsAsync<InvalidOperationException>(() => new ScheduleDeleter(writer).DeleteAsync(Account(withPlan: true), "empty"));

        Assert.Empty(writer.Writes);
    }

    // ---- the Schedules page

    private sealed class FakeDeleter : IScheduleDeleter
    {
        public List<string> Deleted { get; } = [];

        public Exception? Failure { get; set; }

        public Task DeleteAsync(AutomationDetails account, string schedule, CancellationToken cancellationToken = default)
        {
            Deleted.Add(schedule);
            return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
        }
    }

    private static async Task<(SchedulesViewModel Model, FakeDeleter Deleter, FakeConfirm Confirm)> Page(bool withPlan)
    {
        var app = new App
        {
            ReadAutomation = r => r.Subscription == Sample.First
                ? Account(withPlan) with { Schedules = [Part("empty-up"), Part("empty-down")], Links = [Link("empty-up"), Link("empty-down")] }
                : new AutomationDetails(r, null, [], [], [], [], [], []),
        };
        var deleter = new FakeDeleter();
        var model = new SchedulesViewModel(app.Inventory, app.Automation, app.Navigator, null, app.Confirm, null, null, deleter);
        await app.Inventory.RefreshAsync();
        await app.Automation.WhenIdleAsync();
        return (model, deleter, app.Confirm);
    }

    [Fact]
    public async Task Delete_is_offered_only_on_a_schedule_with_no_plan()
    {
        var (empty, _, _) = await Page(withPlan: false);
        var (used, _, _) = await Page(withPlan: true);

        var card = empty.Sections.Single(s => s.Title == "empty");
        Assert.True(card.HasSecondCommand);
        Assert.Equal("Delete", card.SecondCommandText);
        Assert.False(used.Sections.Single(s => s.Title == "empty").HasSecondCommand);
    }

    [Fact]
    public async Task Deleting_asks_first_and_says_it_cannot_be_undone()
    {
        var (model, deleter, confirm) = await Page(withPlan: false);
        var command = (CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)model.Sections.Single(s => s.Title == "empty").SecondCommand!;
        confirm.Answer = false;

        await command.ExecuteAsync(null);

        Assert.Empty(deleter.Deleted);
        var asked = Assert.Single(confirm.Asked);
        Assert.Contains("empty-up and empty-down", asked);
        Assert.Contains("cannot be undone", asked);

        confirm.Answer = true;
        await command.ExecuteAsync(null);

        Assert.Equal(["empty"], deleter.Deleted);
    }

    [Fact]
    public async Task A_refused_delete_stays_in_the_problems_after_the_page_reads_again()
    {
        var (model, deleter, confirm) = await Page(withPlan: false);
        confirm.Answer = true;
        deleter.Failure = new ArmRequestException(403, "AuthorizationFailed", "no");
        var command = (CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)model.Sections.Single(s => s.Title == "empty").SecondCommand!;

        await command.ExecuteAsync(null);

        Assert.Contains(model.Problems, p => p.Contains("could not be deleted") && p.Contains("AuthorizationFailed"));
    }
}
