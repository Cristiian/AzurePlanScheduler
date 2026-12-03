using Microsoft.Extensions.Logging.Abstractions;
using Scaler.Core.Cloud;
using Scaler.Core.Setup;
using Scaler.Wpf.ViewModels;
using static Scaler.Tests.Sample;

namespace Scaler.Tests;

public sealed class SetupViewModelTests
{
    private const string Account = "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Automation/automationAccounts/my-automation";

    private sealed class FakeState(SetupState state) : ISetupStateReader
    {
        public int Reads { get; private set; }

        public Task<SetupState> ReadAsync(
            SetupRequest request,
            SubscriptionInfo planSubscription,
            SubscriptionInfo automationSubscription,
            CancellationToken cancellationToken = default)
        {
            Reads++;
            return Task.FromResult(state);
        }
    }

    private sealed class Rig
    {
        public required SetupViewModel Model { get; init; }

        public required FakeWriter Writer { get; init; }

        public required FakeConfirm Confirm { get; init; }

        public required FakeState State { get; init; }

        public required App App { get; init; }
    }

    private static readonly SetupState Empty = new(false, false, null, [], null, false, false, false, [], []);

    private static async Task<Rig> Make(SetupState? state = null, Func<AutomationRef, AutomationDetails>? automation = null)
    {
        var app = new App();
        if (automation is not null)
        {
            app.ReadAutomation = automation;
        }

        await app.Inventory.RefreshAsync();
        await app.Automation.WhenIdleAsync();
        var writer = new FakeWriter();
        var reader = new FakeArm()
            .Answer("/subscriptions/sub-1/providers/Microsoft.Automation", """{"registrationState":"Registered"}""")
            .Answer(Account, """{"identity":{"principalId":"identity-1"}}""")
            .Answer($"{Account}/runbooks/Scale-Resources", """{"properties":{"state":"Published"}}""");
        var applier = new SetupApplier(writer, reader, new FakeRunbook(), NullLogger<SetupApplier>.Instance, (_, _) => Task.CompletedTask);
        var fake = new FakeState(state ?? Empty);
        var apps = app.Inventory.Inventories[0].Apps;
        var model = new SetupViewModel(
            apps[0],
            apps,
            First,
            new FakeDetailsReader { App = _ => Details },
            app.Automation,
            fake,
            applier,
            app.Confirm,
            app.Navigator,
            NullLogger.Instance);
        await model.ShownAsync();
        return new Rig { Model = model, Writer = writer, Confirm = app.Confirm, State = fake, App = app };
    }

    private static readonly AppDetails Details = new(
        "/site", "/plan", true, true, "1.2", true, false, "", "FtpsOnly", 1, [], 0, false, [], [], [])
    {
        PlanLocation = "eastus",
    };

    [Fact]
    public async Task The_first_step_shows_the_app_the_checks_and_the_accounts_of_its_tenant()
    {
        var rig = await Make();
        var model = rig.Model;

        Assert.Contains(model.Facts, f => f.Label == "App" && f.Value == "app-sub-1");
        Assert.Equal(5, model.FreeChecks.Count);
        Assert.Equal("eastus", model.NewLocation);
        // The account of the first tenant, then the way to create one. The other tenant's account is not offered.
        Assert.Equal(["automation-sub-1 · First", "Create a new Automation account"], model.Accounts.Select(a => a.Label));
        Assert.False(model.SelectedAccount.IsNew);
        Assert.Equal(0, model.Step);
        Assert.False(model.IsBusy);
    }

    [Theory]
    [InlineData("abc", "6 to 50")]
    [InlineData("1-account", "start with a letter")]
    [InlineData("my_account", "letters, digits and hyphens")]
    [InlineData("my-account-", "end with a hyphen")]
    public void An_account_name_must_follow_the_rules_of_azure(string name, string problem) =>
        Assert.Contains(problem, SetupViewModel.AccountNameProblem(name));

    [Fact]
    public void A_good_account_name_has_no_problem() =>
        Assert.Null(SetupViewModel.AccountNameProblem("my-app-plan-automation"));

    [Fact]
    public async Task A_new_account_needs_a_name_a_group_and_a_region_before_the_next_step()
    {
        var rig = await Make(automation: r => new AutomationDetails(r, null, [], [], [], [], [], []) with { });
        var model = rig.Model;
        model.SelectedAccount = model.Accounts.Single(a => a.IsNew);

        model.NewName = "no";
        Assert.Contains("6 to 50", model.ApplicationProblem());
        model.NewName = "good-account";
        model.NewResourceGroup = " ";
        Assert.Contains("resource group", model.ApplicationProblem());
        model.NewResourceGroup = "rg";
        model.NewLocation = "";
        Assert.Contains("region", model.ApplicationProblem());
        model.NewLocation = "eastus";
        Assert.Null(model.ApplicationProblem());

        await model.GoNextCommand.ExecuteAsync(null);
        Assert.Equal(1, model.Step);
    }

    [Fact]
    public async Task The_next_step_is_refused_with_the_reason()
    {
        var rig = await Make();
        var model = rig.Model;
        model.SelectedAccount = model.Accounts.Single(a => a.IsNew);
        model.NewName = "x";

        await model.GoNextCommand.ExecuteAsync(null);

        Assert.Equal(0, model.Step);
        Assert.True(model.HasProblem);
        Assert.Contains("6 to 50", model.Problem);
    }

    [Theory]
    [InlineData("", "Name the schedule")]
    [InlineData("bad name", "letters, digits")]
    public async Task A_schedule_needs_a_usable_name(string name, string problem)
    {
        var rig = await Make();
        rig.Model.ScheduleName = name;

        Assert.Contains(problem, rig.Model.ScheduleProblem());
    }

    [Fact]
    public async Task A_schedule_needs_days_times_a_known_zone_and_different_tiers()
    {
        var rig = await Make();
        var model = rig.Model;
        Assert.Null(model.ScheduleProblem());

        model.UpTime = "7am";
        Assert.Contains("hours and minutes", model.ScheduleProblem());
        model.UpTime = "21:00";
        Assert.Contains("same time", model.ScheduleProblem());
        model.UpTime = "07:00";
        model.TimeZone = "Nowhere/Land";
        Assert.Contains("time zone", model.ScheduleProblem());
        model.TimeZone = "America/Mexico_City";
        model.Instances = "0";
        Assert.Contains("instances", model.ScheduleProblem());
        model.Instances = "1";
        model.SelectedDown = model.UpChoices.First();
        Assert.Contains("must differ", model.ScheduleProblem());
        model.SelectedDown = model.DownChoices.First();
        foreach (var day in model.Days)
        {
            day.IsSelected = false;
        }

        Assert.Contains("at least one day", model.ScheduleProblem());
    }

    [Fact]
    public void Hours_a_week_on_the_higher_tier_follow_the_days_and_the_times()
    {
        var weekdays = new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday };

        Assert.Equal(70, SetupViewModel.HoursUp(weekdays, new TimeOnly(7, 0), new TimeOnly(21, 0)));
        // Scaling down after midnight still counts the hours of that day.
        Assert.Equal(12, SetupViewModel.HoursUp([DayOfWeek.Monday], new TimeOnly(18, 0), new TimeOnly(6, 0)));
        Assert.Equal(14, SetupViewModel.HoursUp([DayOfWeek.Monday, DayOfWeek.Monday], new TimeOnly(7, 0), new TimeOnly(21, 0)));
    }

    [Fact]
    public async Task The_cost_notice_says_how_many_hours_and_that_free_all_week_is_given_up()
    {
        var rig = await Make();
        var model = rig.Model;

        Assert.Contains("70 of 168 hours", model.CostNotice);
        Assert.Contains("adds cost", model.CostNotice);

        model.SelectedDown = model.DownChoices.Single(d => d.Sku == "B1");
        model.SelectedUp = model.UpChoices.Single(u => u.Sku == "B2");
        Assert.DoesNotContain("adds cost", model.CostNotice);
        Assert.Contains("B1 Basic for the rest", model.CostNotice);

        model.UpTime = "nonsense";
        Assert.Equal("", model.CostNotice);
    }

    [Fact]
    public async Task The_request_holds_every_app_on_the_plan_and_what_was_chosen()
    {
        var rig = await Make();
        var model = rig.Model;
        model.SelectedAccount = model.Accounts.Single(a => a.IsNew);
        model.NewName = "my-automation";
        model.NewResourceGroup = "rg";
        model.NewLocation = "eastus";
        model.Instances = "2";
        model.AlwaysOn = false;
        model.SelectedOther = model.OtherTiers[1];

        var request = model.BuildRequest();

        Assert.Equal("plan", request.Plan);
        Assert.Equal("app-sub-1", Assert.Single(request.Sites).Name);
        Assert.False(request.Sites[0].AlwaysOn);
        Assert.Equal(new TierEntry("B1", "Basic", 2), request.Up);
        Assert.Equal(new TierEntry("F1", "Free"), request.Down);
        Assert.Equal("RestoreLater", request.OtherTier);
        Assert.Equal(new AutomationTarget("sub-1", "rg", "my-automation", "eastus"), request.Automation);
        Assert.Equal("weekday", request.Schedule.Name);
        Assert.True(request.Schedule.IsNew);
        Assert.Equal(5, request.Schedule.Days.Count);
        Assert.Equal(new TimeOnly(21, 0), request.Schedule.DownTime);
    }

    [Fact]
    public async Task An_existing_schedule_is_offered_with_its_times_and_used_as_it_is()
    {
        var schedules = new[]
        {
            new ScheduleInfo("office-up", true, "Week", 1, ["Monday"], null, new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.FromHours(-6)), "America/Mexico_City"),
            new ScheduleInfo("office-down", true, "Week", 1, ["Monday"], null, new DateTimeOffset(2026, 12, 2, 18, 0, 0, TimeSpan.FromHours(-6)), "America/Mexico_City"),
            new ScheduleInfo("lonely-up", true, "Week", 1, ["Monday"], null, null, "UTC"),
        };
        var rig = await Make(automation: r => new AutomationDetails(r, null, schedules, [], [], [], [], []));
        var model = rig.Model;

        var option = Assert.Single(model.ExistingSchedules);
        Assert.Equal("office · 09:00–18:00", option.ToString());
        Assert.True(model.HasExistingSchedules);

        model.UsesExisting = true;
        var request = model.BuildRequest();

        Assert.False(model.UsesNewSchedule);
        Assert.False(request.Schedule.IsNew);
        Assert.Equal("office", request.Schedule.Name);
        Assert.Null(model.ScheduleProblem());
    }

    [Fact]
    public async Task Without_an_existing_schedule_only_a_new_one_can_be_made()
    {
        var rig = await Make();

        Assert.False(rig.Model.HasExistingSchedules);
        Assert.True(rig.Model.UsesNewSchedule);
    }

    [Fact]
    public async Task The_review_is_built_from_what_azure_has_and_nothing_is_written_yet()
    {
        var rig = await Make();
        var model = rig.Model;
        model.SelectedAccount = model.Accounts.Single(a => a.IsNew);
        model.NewName = "my-automation";

        await model.GoNextCommand.ExecuteAsync(null);
        await model.GoNextCommand.ExecuteAsync(null);

        Assert.Equal(2, model.Step);
        Assert.Equal(1, rig.State.Reads);
        Assert.Contains(model.Rows, r => r.Title == "Automation account my-automation" && r.StateText == "To create");
        Assert.Contains(model.Rows, r => r.Title == "Runbook Scale-Resources");
        Assert.Contains(model.Rows, r => r.Title == "Schedule weekday-up" && r.StateText == "To create");
        Assert.True(model.NeedsSchedule == false);
        Assert.Empty(model.Blockers);
        Assert.True(model.CanGoNext);
        Assert.Empty(rig.Writer.Writes);
        Assert.Equal("Accept and continue", model.NextText);
    }

    [Fact]
    public async Task A_blocker_keeps_the_review_from_being_accepted()
    {
        var state = Empty with { Denied = ["You cannot assign roles on plan."] };
        var rig = await Make(state);
        var model = rig.Model;
        model.SelectedAccount = model.Accounts.Single(a => a.IsNew);
        model.NewName = "my-automation";

        await model.GoNextCommand.ExecuteAsync(null);
        await model.GoNextCommand.ExecuteAsync(null);

        Assert.Equal(["You cannot assign roles on plan."], model.Blockers);
        Assert.False(model.CanGoNext);
        await model.GoNextCommand.ExecuteAsync(null);
        Assert.Equal(2, model.Step);
    }

    [Fact]
    public async Task Going_back_from_the_review_keeps_the_choices()
    {
        var rig = await Make();
        var model = rig.Model;
        model.SelectedAccount = model.Accounts.Single(a => a.IsNew);
        model.NewName = "my-automation";
        await model.GoNextCommand.ExecuteAsync(null);
        model.ScheduleName = "mornings";
        await model.GoNextCommand.ExecuteAsync(null);

        model.GoBackCommand.Execute(null);
        model.GoBackCommand.Execute(null);

        Assert.Equal(0, model.Step);
        Assert.Equal("my-automation", model.NewName);
        Assert.Equal("mornings", model.ScheduleName);
    }

    private static async Task<Rig> AtApply()
    {
        var rig = await Make();
        var model = rig.Model;
        model.SelectedAccount = model.Accounts.Single(a => a.IsNew);
        model.NewName = "my-automation";
        await model.GoNextCommand.ExecuteAsync(null);
        await model.GoNextCommand.ExecuteAsync(null);
        await model.GoNextCommand.ExecuteAsync(null);
        return rig;
    }

    [Fact]
    public async Task Declining_the_confirmation_writes_nothing()
    {
        var rig = await AtApply();
        rig.Confirm.Answer = false;

        await rig.Model.ApplyChangesCommand.ExecuteAsync(null);

        Assert.Equal(3, rig.Model.Step);
        Assert.Empty(rig.Writer.Writes);
        Assert.False(rig.Model.Applied);
        Assert.Single(rig.Confirm.Asked);
        Assert.Contains("Automation account my-automation", rig.Confirm.Asked[0]);
    }

    [Fact]
    public async Task Applying_writes_the_changes_and_unlocks_the_tests_in_order()
    {
        var rig = await AtApply();
        rig.Confirm.Answer = true;

        Assert.False(rig.Model.CanTestUp);
        await rig.Model.ApplyChangesCommand.ExecuteAsync(null);

        Assert.True(rig.Model.Applied);
        Assert.NotEmpty(rig.Writer.Writes);
        // The schedule is created with the rest, but switched off.
        var switched = rig.Writer.Writes.Where(w => w.Path.Contains("/schedules/") && w.Method == HttpMethod.Patch).ToList();
        Assert.Equal(2, switched.Count);
        Assert.All(switched, w => Assert.Contains("\"isEnabled\":false", w.Body));
        Assert.All(rig.Model.Rows, r => Assert.Equal("Done", r.Result));
        Assert.False(rig.Model.CanApplyChanges);
        Assert.True(rig.Model.CanTestUp);
        Assert.False(rig.Model.CanTestDown);
        Assert.True(rig.Model.NeedsSchedule);
        Assert.False(rig.Model.CanFinish);
    }

    [Fact]
    public async Task A_failed_step_is_shown_on_its_row_and_nothing_after_it_is_written()
    {
        var rig = await AtApply();
        rig.Confirm.Answer = true;
        rig.Writer.Fail("variables/ScalerApps", new ArmRequestException(403, "AuthorizationFailed", "no"));

        await rig.Model.ApplyChangesCommand.ExecuteAsync(null);

        Assert.False(rig.Model.Applied);
        Assert.Contains("Stopped", rig.Model.Status);
        var failed = rig.Model.Rows.Single(r => r.Change.Kind == ChangeKind.AppsVariable);
        Assert.Contains("AuthorizationFailed", failed.Result);
        Assert.Equal(CheckState.Attention, failed.State);
        Assert.DoesNotContain(rig.Writer.Writes, w => w.Path.Contains("ScalerState"));
        Assert.True(rig.Model.CanApplyChanges);
    }

    [Fact]
    public async Task The_schedule_cannot_be_enabled_before_the_tests_and_the_message_says_what_a_test_does()
    {
        var rig = await AtApply();
        rig.Confirm.Answer = false;

        await rig.Model.TestUpCommand.ExecuteAsync(null);

        Assert.Empty(rig.Writer.Writes);
        Assert.Contains("really changes plan", rig.Confirm.Asked.Single());
        Assert.False(rig.Model.CanFinish);
    }

    private static async Task<Rig> ReadyToCreate()
    {
        var rig = await AtApply();
        rig.Confirm.Answer = true;
        await rig.Model.ApplyChangesCommand.ExecuteAsync(null);
        rig.Model.UpPassed = true;
        rig.Model.DownPassed = true;
        return rig;
    }

    [Fact]
    public async Task After_both_tests_the_schedule_is_switched_on_after_a_yes_and_done_turns_on()
    {
        var rig = await ReadyToCreate();
        rig.Writer.Writes.Clear();
        rig.Confirm.Asked.Clear();

        Assert.True(rig.Model.SwitchOn);
        Assert.True(rig.Model.CanChangeSwitch);
        Assert.False(rig.Model.CanFinish);

        await rig.Model.AfterTestsAsync();

        var asked = Assert.Single(rig.Confirm.Asked);
        Assert.Contains("Both tests passed", asked);
        Assert.Equal(2, rig.Writer.Writes.Count);
        Assert.All(rig.Writer.Writes, w =>
        {
            Assert.Equal(HttpMethod.Patch, w.Method);
            Assert.Contains("\"isEnabled\":true", w.Body);
        });
        Assert.Contains("The schedule is on", rig.Model.ScheduleResult);
        Assert.True(rig.Model.CanFinish);
        Assert.False(rig.Model.CanChangeSwitch);
    }

    [Fact]
    public async Task Unticking_the_box_keeps_the_schedule_off_without_asking_and_done_still_turns_on()
    {
        var rig = await ReadyToCreate();
        rig.Writer.Writes.Clear();
        rig.Confirm.Asked.Clear();
        rig.Model.SwitchOn = false;

        await rig.Model.AfterTestsAsync();

        Assert.Empty(rig.Confirm.Asked);
        Assert.Empty(rig.Writer.Writes);
        Assert.Contains("The schedule is off", rig.Model.ScheduleResult);
        Assert.True(rig.Model.CanFinish);
    }

    [Fact]
    public async Task Declining_to_switch_it_on_leaves_it_off_and_the_setup_complete()
    {
        var rig = await ReadyToCreate();
        rig.Writer.Writes.Clear();
        rig.Confirm.Answer = false;

        await rig.Model.AfterTestsAsync();

        Assert.Empty(rig.Writer.Writes);
        Assert.Contains("The schedule is off", rig.Model.ScheduleResult);
        Assert.True(rig.Model.CanFinish);
    }

    [Fact]
    public async Task A_refused_switch_on_is_reported_and_the_schedule_stays_off()
    {
        var rig = await ReadyToCreate();
        rig.Writer.Writes.Clear();
        rig.Writer.Fail("weekday-down", new ArmRequestException(403, "AuthorizationFailed", "no"));

        await rig.Model.AfterTestsAsync();

        Assert.Contains("AuthorizationFailed", rig.Model.ScheduleResult);
        Assert.Contains("stays off", rig.Model.ScheduleResult);
        Assert.True(rig.Model.CanFinish);
    }

    [Fact]
    public async Task Done_is_only_available_once_the_schedule_step_is_complete()
    {
        var rig = await AtApply();

        Assert.False(rig.Model.CanFinish);
        rig.Model.ScheduleDone = true;
        Assert.True(rig.Model.CanFinish);
        rig.Model.IsBusy = true;
        Assert.False(rig.Model.CanFinish);
    }

    [Fact]
    public async Task Done_and_cancel_go_back_to_where_the_setup_was_opened_from()
    {
        var rig = await Make();
        var back = 0;
        rig.App.Navigator.BackRequested += (_, _) => back++;

        rig.Model.CancelCommand.Execute(null);
        rig.Model.DoneCommand.Execute(null);

        Assert.Equal(2, back);
    }
}

public sealed class SetupPlacesTests
{
    private sealed class FakePlaces(Places? places = null, Exception? failure = null) : IPlaceReader
    {
        public Task<Places> ReadAsync(SubscriptionInfo subscription, CancellationToken cancellationToken = default) =>
            failure is null ? Task.FromResult(places!) : Task.FromException<Places>(failure);
    }

    private sealed class NoState : ISetupStateReader
    {
        public Task<SetupState> ReadAsync(SetupRequest request, SubscriptionInfo planSubscription, SubscriptionInfo automationSubscription, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SetupState(false, false, null, [], null, false, false, false, [], []));
    }

    private static async Task<SetupViewModel> Make(IPlaceReader places, string planLocation = "eastus")
    {
        var app = new App();
        await app.Inventory.RefreshAsync();
        var apps = app.Inventory.Inventories[0].Apps;
        var model = new SetupViewModel(
            apps[0], apps, Sample.First,
            new FakeDetailsReader { App = _ => new AppDetails("/s", "/p", true, true, "1.2", true, false, "", "FtpsOnly", 1, [], 0, false, [], [], []) { PlanLocation = planLocation } },
            app.Automation, new NoState(),
            new SetupApplier(new FakeWriter(), new FakeArm(), new FakeRunbook(), Microsoft.Extensions.Logging.Abstractions.NullLogger<SetupApplier>.Instance, (_, _) => Task.CompletedTask),
            app.Confirm, app.Navigator, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, null, places);
        await model.ShownAsync();
        model.SelectedAccount = model.Accounts.Single(a => a.IsNew);
        return model;
    }

    private static readonly Places Found = new(
        ["other", "rg", "Zeta"],
        [new Region("eastus", "East US"), new Region("westeurope", "West Europe")]);

    [Fact]
    public async Task The_groups_and_regions_come_from_the_subscription_and_the_plans_own_are_chosen()
    {
        var model = await Make(new FakePlaces(Found));

        Assert.Equal(["other", "rg", "Zeta"], model.ResourceGroups);
        Assert.Equal("rg", model.NewResourceGroup);
        Assert.Equal(["East US", "West Europe"], model.Regions.Select(r => r.DisplayName));
        Assert.Equal("eastus", model.NewLocation);
        Assert.Equal("East US", model.SelectedRegion!.DisplayName);
        Assert.Equal("", model.RegionNote);
        Assert.Null(model.ApplicationProblem());
    }

    [Fact]
    public async Task A_plan_region_that_has_no_automation_is_not_chosen_and_the_person_is_told()
    {
        var model = await Make(new FakePlaces(Found), "mexicocentral");

        Assert.Null(model.SelectedRegion);
        Assert.Equal("", model.NewLocation);
        Assert.Contains("mexicocentral", model.RegionNote);
        Assert.Contains("Pick the region", model.ApplicationProblem());

        model.SelectedRegion = model.Regions[1];
        Assert.Equal("westeurope", model.NewLocation);
        Assert.Null(model.ApplicationProblem());
    }

    [Fact]
    public async Task A_combo_box_that_clears_its_choice_keeps_the_group_and_the_region()
    {
        var model = await Make(new FakePlaces(Found));

        model.NewResourceGroup = null!;
        model.SelectedRegion = null;

        Assert.Equal("rg", model.NewResourceGroup);
        Assert.Equal("eastus", model.NewLocation);
    }

    [Fact]
    public async Task When_they_cannot_be_read_the_app_group_is_offered_and_the_person_is_told()
    {
        var model = await Make(new FakePlaces(failure: new ArmRequestException(403, "AuthorizationFailed", "no")));

        Assert.Equal(["rg"], model.ResourceGroups);
        Assert.Empty(model.Regions);
        Assert.Contains("could not be read", model.Problem);
        Assert.Contains("Pick the region", model.ApplicationProblem());
    }

    [Fact]
    public async Task The_reader_lists_the_groups_and_the_regions_that_offer_automation_by_their_request_names()
    {
        var arm = new FakeArm()
            .Answer("/subscriptions/sub-1/resourcegroups", """{"value":[{"name":"b-group"},{"name":"A-group"}]}""")
            .Answer("/subscriptions/sub-1/providers/Microsoft.Automation", """
                {"resourceTypes":[
                  {"resourceType":"automationAccounts","locations":["West Europe","East US","Mars"]},
                  {"resourceType":"other","locations":["Japan East"]}]}
                """)
            .Answer("/subscriptions/sub-1/locations", """
                {"value":[
                  {"name":"westeurope","displayName":"West Europe"},
                  {"name":"eastus","displayName":"East US"},
                  {"name":"japaneast","displayName":"Japan East"}]}
                """);

        var places = await new PlaceReader(arm).ReadAsync(Sample.First);

        Assert.Equal(["A-group", "b-group"], places.ResourceGroups);
        Assert.Equal([("eastus", "East US"), ("westeurope", "West Europe")], places.Regions.Select(r => (r.Name, r.DisplayName)));
    }
}
