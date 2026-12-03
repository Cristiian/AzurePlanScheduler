using System.Text.Json.Nodes;
using Scaler.Core.Cloud;
using Scaler.Core.Setup;

namespace Scaler.Tests;

public sealed class ScalerAppsFileTests
{
    private static readonly PlanEntry Entry = new(
        "weekday", "Skip", "sub-1", "my-app-rg", "my-app-plan",
        [new SiteEntry("my-app")], new TierEntry("B1", "Basic", 1), new TierEntry("F1", "Free"));

    [Fact]
    public void An_empty_variable_is_usable_and_a_plan_can_be_added()
    {
        var file = ScalerAppsFile.Parse(null);
        Assert.Equal(ScalerAppsKind.Empty, file.Kind);

        var json = JsonNode.Parse(file.With(Entry).ToJson())!;
        Assert.Equal(2, (int)json["Version"]!);
        var resource = json["Resources"]![0]!;
        Assert.Equal("AppServicePlan", (string)resource["Type"]!);
        Assert.Equal("weekday", (string)resource["Schedule"]!);
        Assert.Equal("Skip", (string)resource["OtherTier"]!);
        Assert.Equal("my-app", (string)resource["Sites"]![0]!["Name"]!);
        Assert.True((bool)resource["Sites"]![0]!["AlwaysOn"]!);
        Assert.Equal(1, (int)resource["Up"]!["Instances"]!);
        Assert.Null(resource["Down"]!["Instances"]);
    }

    [Fact]
    public void The_example_file_is_read_back_unchanged()
    {
        var example = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "apps.v2.example.json"));
        var file = ScalerAppsFile.Parse(example);

        Assert.Equal(ScalerAppsKind.Version2, file.Kind);
        var plan = Assert.Single(file.Plans);
        Assert.Equal("my-app-plan", plan.Plan);
        Assert.Equal(Entry with { SubscriptionId = "<subscription-id>", Sites = plan.Sites }, plan with { Sites = plan.Sites });
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(example), JsonNode.Parse(file.ToJson())));
    }

    [Fact]
    public void Adding_a_plan_keeps_the_others_and_unknown_resource_types()
    {
        var text = """
            {"Version":2,"Resources":[
              {"Type":"SqlDatabase","Schedule":"night","Server":"s","Name":"d"},
              {"Type":"AppServicePlan","Schedule":"weekday","OtherTier":"Apply","SubscriptionId":"sub-1","ResourceGroup":"rg","Plan":"first","Sites":[{"Name":"a","AlwaysOn":false}],"Up":{"Sku":"B1","Tier":"Basic"},"Down":{"Sku":"F1","Tier":"Free"}}
            ]}
            """;

        var added = ScalerAppsFile.Parse(text).With(Entry);

        var resources = JsonNode.Parse(added.ToJson())!["Resources"]!.AsArray();
        Assert.Equal(3, resources.Count);
        Assert.Equal("SqlDatabase", (string)resources[0]!["Type"]!);
        Assert.Equal("first", (string)resources[1]!["Plan"]!);
        Assert.False((bool)resources[1]!["Sites"]![0]!["AlwaysOn"]!);
        Assert.Equal("Apply", (string)resources[1]!["OtherTier"]!);
        Assert.Equal("my-app-plan", (string)resources[2]!["Plan"]!);
    }

    [Fact]
    public void Adding_a_plan_that_is_listed_replaces_its_entry_without_regard_to_case()
    {
        var first = ScalerAppsFile.Parse(null).With(Entry);
        var again = first.With(Entry with { Plan = "MY-APP-PLAN", Up = new TierEntry("B2", "Basic", 2) });

        var plan = Assert.Single(again.Plans);
        Assert.Equal("B2", plan.Up.Sku);
        Assert.Equal(2, plan.Up.Instances);
    }

    [Fact]
    public void The_original_is_not_changed_by_adding()
    {
        var file = ScalerAppsFile.Parse(null);
        _ = file.With(Entry);
        Assert.Empty(file.Plans);
    }

    [Theory]
    [InlineData("""[{"SubscriptionId":"s","ResourceGroup":"g","Plan":"p","Site":"a"}]""", ScalerAppsKind.Version1)]
    [InlineData("""{"Resources":[]}""", ScalerAppsKind.Version1)]
    [InlineData("""{"Version":3,"Resources":[]}""", ScalerAppsKind.Invalid)]
    [InlineData("""{"Version":"2"}""", ScalerAppsKind.Invalid)]
    [InlineData("{ nope", ScalerAppsKind.Invalid)]
    [InlineData("42", ScalerAppsKind.Invalid)]
    [InlineData("""{"Version":2,"Resources":5}""", ScalerAppsKind.Invalid)]
    public void A_variable_that_runbook_2_cannot_read_is_named_and_refused(string text, ScalerAppsKind kind)
    {
        var file = ScalerAppsFile.Parse(text);

        Assert.Equal(kind, file.Kind);
        Assert.False(file.IsUsable);
        Assert.NotEmpty(file.Problem);
        Assert.Throws<InvalidOperationException>(() => file.With(Entry));
    }
}

public sealed class SetupPlannerTests
{
    private const string PrincipalId = "identity-1";

    private static SetupRequest Request(Func<SetupRequest, SetupRequest>? change = null)
    {
        var request = new SetupRequest(
            "sub-1", "my-app-rg", "my-app-plan",
            ["my-app"], [new SiteEntry("my-app")],
            new AutomationTarget("sub-1", "my-app-rg", "my-automation", "eastus"),
            new ScheduleRequest(
                "weekday", true,
                [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday],
                new TimeOnly(7, 0), new TimeOnly(21, 0), "America/Mexico_City"),
            new TierEntry("B1", "Basic", 1),
            new TierEntry("F1", "Free"));
        return change?.Invoke(request) ?? request;
    }

    private static readonly SetupState Nothing = new(false, false, null, [], null, false, false, false, [], []);

    private static SetupState Ready(string? apps = null) => new(
        true, true, PrincipalId,
        [
            new RoleAssignmentInfo(PrincipalId, "ServicePrincipal", RoleRules.WebPlanContributor, "/subscriptions/sub-1/resourceGroups/my-app-rg/providers/Microsoft.Web/serverfarms/my-app-plan"),
            new RoleAssignmentInfo(PrincipalId, "ServicePrincipal", RoleRules.WebsiteContributor, "/subscriptions/sub-1/resourceGroups/my-app-rg/providers/Microsoft.Web/sites/my-app"),
        ],
        apps ?? """{"Version":2,"Resources":[]}""", true, true, true, [], []);

    private static ChangeState State(SetupPlan plan, ChangeKind kind, string? targetStart = null) =>
        plan.Changes.Single(c => c.Kind == kind && (targetStart is null || c.Target.StartsWith(targetStart, StringComparison.Ordinal))).State;

    [Fact]
    public void On_an_empty_subscription_everything_is_created_and_the_schedule_starts_switched_off()
    {
        var plan = SetupPlanner.Build(Request(), Nothing);

        Assert.True(plan.CanApply);
        Assert.Equal(ChangeState.Create, State(plan, ChangeKind.RegisterProvider));
        Assert.Equal(ChangeState.Create, State(plan, ChangeKind.AutomationAccount));
        Assert.Equal(ChangeState.Create, State(plan, ChangeKind.Role, "Web Plan"));
        Assert.Equal(ChangeState.Create, State(plan, ChangeKind.Role, "Website"));
        Assert.Equal(ChangeState.Create, State(plan, ChangeKind.AppsVariable));
        Assert.Equal(ChangeState.Create, State(plan, ChangeKind.StateVariable));
        Assert.Equal(ChangeState.Create, State(plan, ChangeKind.RuntimeEnvironment));
        Assert.Equal(ChangeState.Create, State(plan, ChangeKind.Runbook));
        // The schedule is created with everything else, switched off, after the runbook it runs.
        var schedule = plan.Changes.Where(c => c.Kind is ChangeKind.Schedule or ChangeKind.ScheduleLink).ToList();
        Assert.Equal(4, schedule.Count);
        Assert.All(schedule, c => Assert.Equal(ChangeState.Create, c.State));
        Assert.True(plan.Changes.ToList().IndexOf(schedule[0]) > plan.Changes.ToList().FindIndex(c => c.Kind == ChangeKind.Runbook));
        Assert.Contains("switched off", schedule[0].Note);
    }

    [Fact]
    public void What_exists_is_left_alone()
    {
        var plan = SetupPlanner.Build(Request(), Ready());

        Assert.True(plan.CanApply);
        Assert.Equal(ChangeState.Exists, State(plan, ChangeKind.RegisterProvider));
        Assert.Equal(ChangeState.Exists, State(plan, ChangeKind.AutomationAccount));
        Assert.Equal(ChangeState.Exists, State(plan, ChangeKind.Role, "Web Plan"));
        Assert.Equal(ChangeState.Exists, State(plan, ChangeKind.Role, "Website"));
        Assert.Equal(ChangeState.Update, State(plan, ChangeKind.AppsVariable));
        Assert.Equal(ChangeState.Exists, State(plan, ChangeKind.StateVariable));
        Assert.Equal(ChangeState.Exists, State(plan, ChangeKind.RuntimeEnvironment));
        Assert.Equal(ChangeState.Update, State(plan, ChangeKind.Runbook));
    }

    [Fact]
    public void A_role_held_higher_up_counts_and_a_missing_one_is_created()
    {
        var state = Ready() with
        {
            Assignments =
            [
                new RoleAssignmentInfo(PrincipalId, "ServicePrincipal", RoleRules.Contributor, "/subscriptions/sub-1/resourceGroups/my-app-rg"),
            ],
        };
        var plan = SetupPlanner.Build(Request(), state);
        Assert.Equal(ChangeState.Exists, State(plan, ChangeKind.Role, "Web Plan"));
        Assert.Equal(ChangeState.Exists, State(plan, ChangeKind.Role, "Website"));

        var other = SetupPlanner.Build(Request(), state with { Assignments = [] });
        Assert.Equal(ChangeState.Create, State(other, ChangeKind.Role, "Web Plan"));
    }

    [Fact]
    public void Every_listed_app_gets_its_own_role()
    {
        var request = Request(r => r with
        {
            SitesOnPlan = ["my-app", "second"],
            Sites = [new SiteEntry("my-app"), new SiteEntry("second", false)],
        });

        var plan = SetupPlanner.Build(request, Ready());

        Assert.Equal(ChangeState.Create, plan.Changes.Single(c => c.Target == "Website Contributor on second").State);
        Assert.True(plan.CanApply);
    }

    [Fact]
    public void An_app_on_the_plan_that_is_not_listed_blocks_the_setup()
    {
        var plan = SetupPlanner.Build(Request(r => r with { SitesOnPlan = ["my-app", "forgotten"] }), Ready());

        Assert.False(plan.CanApply);
        Assert.Contains("forgotten", Assert.Single(plan.Blockers));
    }

    [Fact]
    public void The_new_value_of_the_variable_adds_this_plan_to_the_others()
    {
        var existing = """
            {"Version":2,"Resources":[{"Type":"AppServicePlan","Schedule":"weekday","OtherTier":"Skip","SubscriptionId":"sub-1","ResourceGroup":"rg","Plan":"first","Sites":[{"Name":"a","AlwaysOn":true}],"Up":{"Sku":"B1","Tier":"Basic"},"Down":{"Sku":"F1","Tier":"Free"}}]}
            """;

        var plan = SetupPlanner.Build(Request(), Ready(existing));

        var file = ScalerAppsFile.Parse(plan.AppsJson);
        Assert.Equal(["first", "my-app-plan"], file.Plans.Select(p => p.Plan));
    }

    [Fact]
    public void A_variable_that_is_already_the_result_is_not_rewritten()
    {
        var first = SetupPlanner.Build(Request(), Ready());
        var again = SetupPlanner.Build(Request(), Ready(first.AppsJson));

        Assert.Equal(ChangeState.Exists, State(again, ChangeKind.AppsVariable));
    }

    [Fact]
    public void A_plan_cannot_move_to_another_schedule_by_setting_it_up_again()
    {
        var first = SetupPlanner.Build(Request(), Ready());
        var other = Request(r => r with { Schedule = r.Schedule with { Name = "night" } });

        var plan = SetupPlanner.Build(other, Ready(first.AppsJson));

        Assert.False(plan.CanApply);
        Assert.Contains("weekday", Assert.Single(plan.Blockers));
    }

    [Theory]
    [InlineData("""[{"SubscriptionId":"s","ResourceGroup":"g","Plan":"p","Site":"a"}]""", "version 1")]
    [InlineData("{ nope", "not valid JSON")]
    public void A_variable_runbook_2_cannot_read_blocks_the_setup(string text, string reason)
    {
        var plan = SetupPlanner.Build(Request(), Ready(text));

        Assert.False(plan.CanApply);
        Assert.Contains(reason, Assert.Single(plan.Blockers));
        Assert.Equal("", plan.AppsJson);
    }

    [Fact]
    public void Choices_that_make_no_sense_block_the_setup()
    {
        Assert.Contains("differ", Single(Request(r => r with { Down = new TierEntry("b1", "Basic") })));
        Assert.Contains("instance count",Single(Request(r => r with { Up = new TierEntry("B1", "Basic", 0) })));
        Assert.Contains("another tier", Single(Request(r => r with { OtherTier = "Maybe" })));
        Assert.Contains("name", Single(Request(r => r with { Schedule = r.Schedule with { Name = " " } })));
        Assert.Contains("day", Single(Request(r => r with { Schedule = r.Schedule with { Days = [] } })));
        Assert.Contains("same time", Single(Request(r => r with { Schedule = r.Schedule with { DownTime = r.Schedule.UpTime } })));
        Assert.Contains("No app", Single(Request(r => r with { Sites = [], SitesOnPlan = [] })));

        static string Single(SetupRequest request) =>
            Assert.Single(SetupPlanner.Build(request, Ready()).Blockers);
    }

    [Fact]
    public void A_schedule_that_exists_is_used_as_it_is()
    {
        var schedules = new[] { Schedule("weekday-up"), Schedule("weekday-down") };
        var request = Request(r => r with { Schedule = r.Schedule with { IsNew = false, Days = [] } });

        var plan = SetupPlanner.Build(request, Ready() with { Schedules = schedules });

        Assert.True(plan.CanApply);
        Assert.Equal(ChangeState.Exists, State(plan, ChangeKind.Schedule, "weekday-up"));
        Assert.Equal(ChangeState.Create, State(plan, ChangeKind.ScheduleLink, "weekday-up"));
    }

    [Fact]
    public void An_existing_schedule_that_is_not_there_blocks_the_setup()
    {
        var request = Request(r => r with { Schedule = r.Schedule with { IsNew = false } });

        var plan = SetupPlanner.Build(request, Ready() with { Schedules = [Schedule("weekday-up")] });

        Assert.False(plan.CanApply);
    }

    [Fact]
    public void A_link_to_this_runbook_is_kept_and_a_link_to_another_one_blocks()
    {
        var schedules = new[] { Schedule("weekday-up"), Schedule("weekday-down") };
        var mine = new ScheduleLink("l1", "weekday-up", SetupPlanner.RunbookName, new Dictionary<string, string>());
        var production = new ScheduleLink("l2", "weekday-down", "Scale-AppServicePlan", new Dictionary<string, string>());

        var existingSchedule = Request(r => r with { Schedule = r.Schedule with { IsNew = false } });
        var linked = SetupPlanner.Build(existingSchedule, Ready() with { Schedules = schedules, Links = [mine] });
        Assert.True(linked.CanApply);
        Assert.Equal(ChangeState.Exists, State(linked, ChangeKind.ScheduleLink, "weekday-up"));
        Assert.Equal(ChangeState.Create, State(linked, ChangeKind.ScheduleLink, "weekday-down"));

        var clash = SetupPlanner.Build(existingSchedule, Ready() with { Schedules = schedules, Links = [production] });
        Assert.False(clash.CanApply);
        Assert.Contains("Scale-AppServicePlan", Assert.Single(clash.Blockers));
    }

    [Fact]
    public void Only_changes_that_write_are_counted_as_writes()
    {
        var plan = SetupPlanner.Build(Request(), Ready());

        Assert.Contains(plan.Changes, c => !c.WritesAzure);
        Assert.Contains(plan.Changes, c => c.WritesAzure);
    }

    private static ScheduleInfo Schedule(string name) =>
        new(name, true, "Week", 1, ["Monday"], null, null, "America/Mexico_City");
}
