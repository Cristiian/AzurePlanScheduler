using System.Text.Json;
using Scaler.Core.Cloud;
using Scaler.Core.Setup;
using Scaler.Wpf.ViewModels;

namespace Scaler.Tests;

public sealed class AppOperatorTests
{
    private const string Plan = "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Web/serverfarms/plan";
    private const string Site = "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Web/sites/my-app";

    private static PlanEntry Entry(bool alwaysOn = true) => new(
        "office", "Skip", "sub-1", "rg", "plan", [new SiteEntry("my-app", alwaysOn)],
        new TierEntry("B1", "Basic", 2), new TierEntry("F1", "Free"));

    private static FakeArm Azure(
        string sku = "B1", int capacity = 1, bool alwaysOn = true, string apps = """{"value":[{"name":"my-app"}]}""",
        string slots = """{"value":[]}""", string site = """{"properties":{"hostNameSslStates":[{"name":"my-app.azurewebsites.net","sslState":"Disabled"}]}}""") =>
        new FakeArm()
            .Answer(Plan, "{\"sku\":{\"name\":\"" + sku + "\",\"capacity\":" + capacity + "}}")
            .Answer($"{Plan}/sites", apps)
            .Answer(Site, site)
            .Answer($"{Site}/slots", slots)
            .Answer($"{Site}/config/web", "{\"properties\":{\"alwaysOn\":" + (alwaysOn ? "true" : "false") + "}}");

    private static AppOperator Operator(FakeArm arm, FakeWriter writer) => new(arm, writer, (_, _) => Task.CompletedTask);

    [Fact]
    public async Task Restart_stop_and_start_are_posts_to_the_app()
    {
        var writer = new FakeWriter();
        var operate = Operator(new FakeArm(), writer);

        await operate.RestartAsync(Sample.First, Site);
        await operate.StopAsync(Sample.First, Site);
        await operate.StartAsync(Sample.First, Site);

        Assert.All(writer.Writes, w => Assert.Equal(HttpMethod.Post, w.Method));
        Assert.Equal(
            [$"{Site}/restart?api-version=2023-12-01", $"{Site}/stop?api-version=2023-12-01", $"{Site}/start?api-version=2023-12-01"],
            writer.Writes.Select(w => w.Path));
    }

    [Fact]
    public async Task Scaling_down_turns_always_on_off_first_and_then_changes_the_tier()
    {
        var writer = new FakeWriter();

        var result = await Operator(Azure(), writer).ScaleDownAsync(Sample.First, Entry());

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal([$"{Site}/config/web?api-version=2023-12-01", $"{Plan}?api-version=2023-12-01"], writer.Writes.Select(w => w.Path));
        Assert.Contains("\"alwaysOn\":false", writer.Writes[0].Body);
        using var sku = JsonDocument.Parse(writer.Writes[1].Body!);
        Assert.Equal("F1", sku.RootElement.GetProperty("sku").GetProperty("name").GetString());
        // The tier used outside hours never sets an instance count.
        Assert.False(sku.RootElement.GetProperty("sku").TryGetProperty("capacity", out _));
    }

    [Theory]
    [InlineData(2, """{"value":[{"name":"my-app"}]}""", """{"value":[]}""", "2 instances")]
    [InlineData(1, """{"value":[{"name":"my-app"},{"name":"other"}]}""", """{"value":[]}""", "'other'")]
    [InlineData(1, """{"value":[{"name":"my-app"}]}""", """{"value":[{"name":"staging"}]}""", "deployment slot")]
    public async Task Nothing_is_changed_when_something_blocks_the_smaller_tier(int capacity, string apps, string slots, string reason)
    {
        var writer = new FakeWriter();

        var result = await Operator(Azure(capacity: capacity, apps: apps, slots: slots), writer).ScaleDownAsync(Sample.First, Entry());

        Assert.False(result.Succeeded);
        Assert.Contains("Nothing was changed", result.Message);
        Assert.Contains(reason, result.Message);
        Assert.Empty(writer.Writes);
    }

    [Fact]
    public void Custom_domains_and_the_virtual_network_block_the_free_tier()
    {
        var site = new SiteReading("my-app", [("my-app.azurewebsites.net", "Disabled"), ("www.example.com", "SniEnabled")], true, 0);

        var blockers = DownBlockers.Check(Entry(), 1, ["my-app"], [site]);

        Assert.Equal(2, blockers.Count);
        Assert.Contains(blockers, b => b.Contains("virtual network"));
        Assert.Contains(blockers, b => b.Contains("TLS binding") && b.Contains("www.example.com"));
        // A tier that is neither Free nor Shared only cares about apps that are not listed.
        var basic = Entry() with { Down = new TierEntry("B1", "Basic") };
        Assert.Empty(DownBlockers.Check(basic, 3, ["my-app"], [site]));
    }

    [Fact]
    public async Task A_refused_tier_change_puts_always_on_back()
    {
        var writer = new FakeWriter().Fail("serverfarms/plan?", new ArmRequestException(409, "Conflict", "quota"));

        var result = await Operator(Azure(), writer).ScaleDownAsync(Sample.First, Entry());

        Assert.False(result.Succeeded);
        Assert.Contains("refused", result.Message);
        Assert.Contains("\"alwaysOn\":true", writer.Writes[^1].Body);
    }

    [Fact]
    public async Task Scaling_up_changes_the_tier_with_its_instances_and_then_always_on()
    {
        var writer = new FakeWriter();

        var result = await Operator(Azure(alwaysOn: false), writer).ScaleUpAsync(Sample.First, Entry());

        Assert.True(result.Succeeded, result.Message);
        using var sku = JsonDocument.Parse(writer.Writes[0].Body!);
        Assert.Equal(2, sku.RootElement.GetProperty("sku").GetProperty("capacity").GetInt32());
        Assert.Contains("\"alwaysOn\":true", writer.Writes[1].Body);
    }

    [Fact]
    public async Task Scaling_up_reports_an_always_on_that_was_refused()
    {
        var writer = new FakeWriter().Fail("config/web", new ArmRequestException(409, "Conflict", "no"));

        var result = await Operator(Azure(alwaysOn: false), writer).ScaleUpAsync(Sample.First, Entry());

        Assert.False(result.Succeeded);
        Assert.Contains("The tier changed", result.Message);
    }
}

public sealed class AppActionTests
{
    private sealed class FakeOperator : IAppOperator
    {
        public List<string> Done { get; } = [];

        public ScaleResult Result { get; set; } = ScaleResult.Done;

        public Exception? Failure { get; set; }

        private Task Note(string what)
        {
            Done.Add(what);
            return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
        }

        public Task RestartAsync(SubscriptionInfo subscription, string siteId, CancellationToken cancellationToken = default) => Note("restart");

        public Task StopAsync(SubscriptionInfo subscription, string siteId, CancellationToken cancellationToken = default) => Note("stop");

        public Task StartAsync(SubscriptionInfo subscription, string siteId, CancellationToken cancellationToken = default) => Note("start");

        public async Task<ScaleResult> ScaleUpAsync(SubscriptionInfo subscription, PlanEntry entry, CancellationToken cancellationToken = default)
        {
            await Note("up");
            return Result;
        }

        public async Task<ScaleResult> ScaleDownAsync(SubscriptionInfo subscription, PlanEntry entry, CancellationToken cancellationToken = default)
        {
            await Note("down");
            return Result;
        }
    }

    private static AppServiceInfo App(string state = "Running") => new("sub-1", "rg", "my-app", "plan", "F1 Free", 1, state, "/plan");

    private static readonly ManagedPlan Managed = new(
        "sub-1/rg/plan", "office", 2,
        new PlanEntry("office", "Skip", "sub-1", "rg", "plan", [new SiteEntry("my-app")], new TierEntry("B1", "Basic"), new TierEntry("F1", "Free")));

    private static IReadOnlyList<PageAction> Actions(FakeOperator operate, string state = "Running", ManagedPlan? managed = null, Action? reread = null) =>
        AppActions.For(App(state), "/site", Sample.First, managed, operate, () =>
        {
            reread?.Invoke();
            return Task.CompletedTask;
        });

    [Fact]
    public void A_running_app_can_be_restarted_or_stopped_and_a_stopped_one_started()
    {
        Assert.Equal(["Restart", "Stop"], Actions(new FakeOperator()).Select(a => a.Text));
        Assert.Equal(["Start"], Actions(new FakeOperator(), "Stopped").Select(a => a.Text));
    }

    [Fact]
    public void Only_a_plan_the_app_schedules_can_be_scaled_and_the_buttons_name_the_tiers()
    {
        var actions = Actions(new FakeOperator(), managed: Managed);

        Assert.Equal(["Restart", "Stop", "Scale up now (B1)", "Scale down now (F1)"], actions.Select(a => a.Text));
        var down = actions[3];
        Assert.Contains("now F1 Free", down.Message);
        Assert.Contains("to F1 Free", down.Message);
        Assert.Contains("'office'", down.Message);
        Assert.Contains("Nothing is changed if something blocks", down.Message);
        // A version 1 list has no tiers of its own, so it offers no scaling.
        Assert.Equal(2, Actions(new FakeOperator(), managed: new ManagedPlan("sub-1/rg/plan", "", 1, null)).Count);
    }

    [Fact]
    public async Task Each_action_does_its_change_and_then_reads_again()
    {
        var operate = new FakeOperator();
        var reads = 0;
        foreach (var action in Actions(operate, managed: Managed, reread: () => reads++))
        {
            Assert.Null(await action.Run());
        }

        Assert.Equal(["restart", "stop", "up", "down"], operate.Done);
        Assert.Equal(4, reads);
    }

    [Fact]
    public async Task A_scale_that_could_not_be_done_gives_the_reason()
    {
        var operate = new FakeOperator { Result = new ScaleResult(false, "Nothing was changed. blocked") };

        var problem = await Actions(operate, managed: Managed)[3].Run();

        Assert.Equal("Nothing was changed. blocked", problem);
    }

    // ---- the screen

    private static (DetailViewModel Model, FakeConfirm Confirm, FakeOperator Operator) Screen(FakeOperator? operate = null)
    {
        operate ??= new FakeOperator();
        var confirm = new FakeConfirm();
        var model = new DetailViewModel(
            "my-app",
            () => Task.FromResult(new SectionResult([], [], Actions(operate))),
            confirm);
        return (model, confirm, operate);
    }

    [Fact]
    public async Task Declining_does_nothing()
    {
        var (model, confirm, operate) = Screen();
        await model.ShownAsync();
        confirm.Answer = false;

        await model.RunActionCommand.ExecuteAsync(model.Actions[0]);

        Assert.Empty(operate.Done);
        Assert.Contains("restarts my-app", confirm.Asked.Single());
        Assert.True(model.IsIdle);
    }

    [Fact]
    public async Task After_a_yes_it_runs_and_the_screen_is_idle_again()
    {
        var (model, confirm, operate) = Screen();
        await model.ShownAsync();
        confirm.Answer = true;

        await model.RunActionCommand.ExecuteAsync(model.Actions[1]);

        Assert.Equal(["stop"], operate.Done);
        Assert.True(model.IsIdle);
        Assert.Equal("", model.WorkingText);
        Assert.Empty(model.Problems);
    }

    [Fact]
    public async Task A_refusal_is_shown_after_the_screen_reads_again()
    {
        var (model, confirm, _) = Screen(new FakeOperator { Failure = new ArmRequestException(403, "AuthorizationFailed", "no") });
        await model.ShownAsync();
        confirm.Answer = true;

        await model.RunActionCommand.ExecuteAsync(model.Actions[0]);

        Assert.Contains("Restart", model.Problems[0]);
        Assert.Contains("AuthorizationFailed", model.Problems[0]);
        Assert.True(model.IsIdle);
    }
}

public sealed class ScaleButtonStateTests
{
    private static readonly ManagedPlan Managed = new(
        "sub-1/rg/plan", "office", 2,
        new PlanEntry("office", "Skip", "sub-1", "rg", "plan", [new SiteEntry("my-app")], new TierEntry("B1", "Basic", 1), new TierEntry("F1", "Free")));

    private sealed class NoOperator : IAppOperator
    {
        public Task RestartAsync(SubscriptionInfo subscription, string siteId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(SubscriptionInfo subscription, string siteId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StartAsync(SubscriptionInfo subscription, string siteId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ScaleResult> ScaleUpAsync(SubscriptionInfo subscription, PlanEntry entry, CancellationToken cancellationToken = default) => Task.FromResult(ScaleResult.Done);

        public Task<ScaleResult> ScaleDownAsync(SubscriptionInfo subscription, PlanEntry entry, CancellationToken cancellationToken = default) => Task.FromResult(ScaleResult.Done);
    }

    private static (PageAction Up, PageAction Down) Buttons(string tier, int? instances = 1, bool? alwaysOn = true)
    {
        var app = new AppServiceInfo("sub-1", "rg", "my-app", "plan", tier, 1, "Running", "/plan");
        var actions = AppActions.For(app, "/site", Sample.First, Managed, new NoOperator(), () => Task.CompletedTask, instances, alwaysOn);
        return (actions.Single(a => a.Text.StartsWith("Scale up")), actions.Single(a => a.Text.StartsWith("Scale down")));
    }

    [Fact]
    public void On_the_free_tier_only_scaling_up_is_offered()
    {
        var (up, down) = Buttons("F1 Free", alwaysOn: false);

        Assert.True(up.Enabled);
        Assert.False(down.Enabled);
        Assert.Equal("The plan is already on F1.", down.Hint);
    }

    [Fact]
    public void On_the_tier_used_during_hours_only_scaling_down_is_offered()
    {
        var (up, down) = Buttons("B1 Basic");

        Assert.False(up.Enabled);
        Assert.Equal("The plan is already on B1.", up.Hint);
        Assert.True(down.Enabled);
    }

    [Fact]
    public void Scaling_up_stays_offered_while_the_instances_or_always_on_differ()
    {
        Assert.True(Buttons("B1 Basic", instances: 2).Up.Enabled);
        Assert.True(Buttons("B1 Basic", alwaysOn: false).Up.Enabled);
        // What could not be read is not taken as a difference.
        Assert.False(Buttons("B1 Basic", instances: null, alwaysOn: null).Up.Enabled);
    }

    [Fact]
    public void On_a_third_tier_both_are_offered()
    {
        var (up, down) = Buttons("S1 Standard");

        Assert.True(up.Enabled);
        Assert.True(down.Enabled);
    }

    [Fact]
    public async Task A_button_that_is_off_runs_nothing()
    {
        var confirm = new FakeConfirm { Answer = true };
        var model = new DetailViewModel("my-app", () => Task.FromResult(new SectionResult([], [])), confirm);

        await model.RunActionCommand.ExecuteAsync(Buttons("F1 Free").Down);

        Assert.Empty(confirm.Asked);
    }
}
