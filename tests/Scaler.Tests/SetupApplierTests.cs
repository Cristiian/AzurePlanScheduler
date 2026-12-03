using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Scaler.Core.Cloud;
using Scaler.Core.Setup;

namespace Scaler.Tests;

internal sealed class FakeWriter : IArmWriter
{
    private readonly Dictionary<string, Exception> _failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _failuresLeft = new(StringComparer.OrdinalIgnoreCase);

    public List<ArmWrite> Writes { get; } = [];

    public FakeWriter Fail(string pathPart, Exception error, int times = int.MaxValue)
    {
        _failures[pathPart] = error;
        _failuresLeft[pathPart] = times;
        return this;
    }

    public Task<JsonElement?> SendAsync(SubscriptionInfo subscription, ArmWrite write, CancellationToken cancellationToken = default)
    {
        Writes.Add(write);
        foreach (var (part, error) in _failures)
        {
            if (write.Path.Contains(part, StringComparison.OrdinalIgnoreCase) && _failuresLeft[part] > 0)
            {
                _failuresLeft[part]--;
                return Task.FromException<JsonElement?>(error);
            }
        }

        return Task.FromResult<JsonElement?>(null);
    }
}

internal sealed class FakeRunbook(string text = "# runbook") : IRunbookSource
{
    public string Read() => text;
}

public sealed class SetupApplierTests
{
    private const string Account = "/subscriptions/sub-1/resourceGroups/my-app-rg/providers/Microsoft.Automation/automationAccounts/my-automation";
    private const string Api = "?api-version=2024-10-23";

    private static readonly SubscriptionInfo Subscription = Sample.First;
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 18, 0, 0, TimeSpan.Zero);

    private static SetupRequest Request() => new(
        "sub-1", "my-app-rg", "my-app-plan",
        ["my-app"], [new SiteEntry("my-app")],
        new AutomationTarget("sub-1", "my-app-rg", "my-automation", "eastus"),
        new ScheduleRequest(
            "weekday", true,
            [DayOfWeek.Monday, DayOfWeek.Friday],
            new TimeOnly(7, 0), new TimeOnly(21, 0), "America/Mexico_City"),
        new TierEntry("B1", "Basic", 1),
        new TierEntry("F1", "Free"));

    private static readonly SetupState Nothing = new(false, false, null, [], null, false, false, false, [], []);

    private static SetupPlan PlanFor(SetupState state) => SetupPlanner.Build(Request(), state);

    private static FakeArm Reader() => new FakeArm()
        .Answer("/subscriptions/sub-1/providers/Microsoft.Automation", """{"registrationState":"Registered"}""")
        .Answer(Account, """{"identity":{"principalId":"identity-1"}}""")
        .Answer($"{Account}/runbooks/Scale-Resources", """{"properties":{"state":"Published"}}""");

    private static SetupApplier Applier(FakeWriter writer, FakeArm? reader = null, List<TimeSpan>? waits = null) => new(
        writer,
        reader ?? Reader(),
        new FakeRunbook("# the runbook"),
        NullLogger<SetupApplier>.Instance,
        (wait, _) =>
        {
            waits?.Add(wait);
            return Task.CompletedTask;
        },
        () => Now);

    private static Task<SetupOutcome> Apply(SetupApplier applier, SetupPlan plan, List<SetupProgress>? progress = null) =>
        applier.ApplyAsync(
            SetupConfirmation.Confirm(plan),
            Subscription,
            Subscription,
            progress is null ? null : new Progress(progress));

    private sealed class Progress(List<SetupProgress> into) : IProgress<SetupProgress>
    {
        public void Report(SetupProgress value) => into.Add(value);
    }

    [Fact]
    public async Task A_plan_with_blockers_cannot_be_confirmed()
    {
        var plan = SetupPlanner.Build(Request() with { Up = new TierEntry("F1", "Free") }, Nothing);

        Assert.Throws<InvalidOperationException>(() => SetupConfirmation.Confirm(plan));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task On_an_empty_subscription_every_step_is_written_in_order_and_the_schedule_comes_last()
    {
        var writer = new FakeWriter();

        var outcome = await Apply(Applier(writer), PlanFor(Nothing));

        Assert.True(outcome.Succeeded, outcome.Message);
        var steps = writer.Writes.Select(w => $"{w.Method} {w.Path.Split('?')[0]}").ToList();
        Assert.Equal(
            [
                "POST /subscriptions/sub-1/providers/Microsoft.Automation/register",
                $"PUT {Account}",
                "PUT " + PlanId + "/providers/Microsoft.Authorization/roleAssignments/" + steps[2].Split('/')[^1],
                "PUT " + SiteId + "/providers/Microsoft.Authorization/roleAssignments/" + steps[3].Split('/')[^1],
                $"PUT {Account}/variables/ScalerApps",
                $"PUT {Account}/variables/ScalerState",
                $"PUT {Account}/runtimeEnvironments/PowerShell-7.6",
                $"PUT {Account}/runbooks/Scale-Resources",
                $"PUT {Account}/runbooks/Scale-Resources/draft/content",
                $"POST {Account}/runbooks/Scale-Resources/publish",
                $"PUT {Account}/schedules/weekday-up",
                $"PATCH {Account}/schedules/weekday-up",
                "PUT " + Account + "/jobSchedules/" + steps[12].Split('/')[^1],
                $"PUT {Account}/schedules/weekday-down",
                $"PATCH {Account}/schedules/weekday-down",
                "PUT " + Account + "/jobSchedules/" + steps[15].Split('/')[^1],
            ],
            steps);
    }

    private const string PlanId = "/subscriptions/sub-1/resourceGroups/my-app-rg/providers/Microsoft.Web/serverfarms/my-app-plan";
    private const string SiteId = "/subscriptions/sub-1/resourceGroups/my-app-rg/providers/Microsoft.Web/sites/my-app";

    [Fact]
    public async Task The_account_gets_a_managed_identity_and_the_runbook_is_the_shipped_script()
    {
        var writer = new FakeWriter();

        await Apply(Applier(writer), PlanFor(Nothing));

        using var account = JsonDocument.Parse(writer.Writes.Single(w => w.Path == $"{Account}?api-version=2023-11-01").Body!);
        Assert.Equal("SystemAssigned", account.RootElement.GetProperty("identity").GetProperty("type").GetString());
        Assert.Equal("eastus", account.RootElement.GetProperty("location").GetString());

        var content = writer.Writes.Single(w => w.Path.Contains("/draft/content"));
        Assert.Equal("# the runbook", content.Body);
        Assert.Equal("text/powershell", content.ContentType);

        using var runbook = JsonDocument.Parse(writer.Writes.Single(w => w.Path == $"{Account}/runbooks/Scale-Resources{Api}").Body!);
        Assert.Equal("PowerShell", runbook.RootElement.GetProperty("properties").GetProperty("runbookType").GetString());
        Assert.Equal("PowerShell-7.6", runbook.RootElement.GetProperty("properties").GetProperty("runtimeEnvironment").GetString());
    }

    [Fact]
    public async Task The_variable_holds_the_plan_as_a_json_encoded_string_and_the_state_starts_empty()
    {
        var writer = new FakeWriter();
        var plan = PlanFor(Nothing);

        await Apply(Applier(writer), plan);

        using var apps = JsonDocument.Parse(writer.Writes.Single(w => w.Path == $"{Account}/variables/ScalerApps{Api}").Body!);
        var value = apps.RootElement.GetProperty("properties").GetProperty("value").GetString()!;
        Assert.Equal(plan.AppsJson, JsonSerializer.Deserialize<string>(value));
        Assert.Contains(ScalerAppsFile.Parse(JsonSerializer.Deserialize<string>(value)).Plans, p => p.Plan == "my-app-plan");

        using var state = JsonDocument.Parse(writer.Writes.Single(w => w.Path == $"{Account}/variables/ScalerState{Api}").Body!);
        Assert.Equal("{}", JsonSerializer.Deserialize<string>(state.RootElement.GetProperty("properties").GetProperty("value").GetString()!));
    }

    [Fact]
    public async Task Roles_go_to_the_identity_of_the_account_at_the_scope_of_the_plan_and_each_app()
    {
        var writer = new FakeWriter();

        await Apply(Applier(writer), PlanFor(Nothing));

        var roles = writer.Writes.Where(w => w.Path.Contains("roleAssignments")).ToList();
        Assert.Equal(2, roles.Count);
        Assert.StartsWith(PlanId + "/providers/Microsoft.Authorization/roleAssignments/", roles[0].Path);
        using var body = JsonDocument.Parse(roles[0].Body!);
        var properties = body.RootElement.GetProperty("properties");
        Assert.Equal("identity-1", properties.GetProperty("principalId").GetString());
        Assert.Equal("ServicePrincipal", properties.GetProperty("principalType").GetString());
        Assert.EndsWith(RoleRules.WebPlanContributor, properties.GetProperty("roleDefinitionId").GetString());
    }

    [Fact]
    public async Task What_exists_is_not_written_again()
    {
        var principal = "identity-1";
        var ready = new SetupState(
            true, true, principal,
            [
                new RoleAssignmentInfo(principal, "ServicePrincipal", RoleRules.WebPlanContributor, PlanId),
                new RoleAssignmentInfo(principal, "ServicePrincipal", RoleRules.WebsiteContributor, SiteId),
            ],
            """{"Version":2,"Resources":[]}""", true, true, true, [], []);
        var writer = new FakeWriter();

        await Apply(Applier(writer), PlanFor(ready));

        Assert.DoesNotContain(writer.Writes, w => w.Path.Contains("register") || w.Path.Contains("roleAssignments")
            || w.Path.Contains("ScalerState") || w.Path.Contains("runtimeEnvironments") || w.Path == $"{Account}?api-version=2023-11-01");
        Assert.Contains(writer.Writes, w => w.Path.Contains("ScalerApps"));
        Assert.Contains(writer.Writes, w => w.Path.Contains("/publish"));
    }

    [Fact]
    public async Task It_stops_at_the_first_step_that_fails_and_says_which()
    {
        var writer = new FakeWriter().Fail("variables/ScalerApps", new ArmRequestException(403, "AuthorizationFailed", "no"));
        var progress = new List<SetupProgress>();

        var outcome = await Apply(Applier(writer), PlanFor(Nothing), progress);

        Assert.False(outcome.Succeeded);
        Assert.Contains("ScalerApps", outcome.Message);
        Assert.Contains("AuthorizationFailed", outcome.Message);
        Assert.DoesNotContain(writer.Writes, w => w.Path.Contains("ScalerState") || w.Path.Contains("runbooks"));
        var failed = Assert.Single(progress, p => p.Status == StepStatus.Failed);
        Assert.Equal(ChangeKind.AppsVariable, failed.Change.Kind);
    }

    [Fact]
    public async Task A_role_whose_identity_is_not_known_yet_is_tried_again_and_an_existing_one_counts()
    {
        var waits = new List<TimeSpan>();
        var writer = new FakeWriter()
            .Fail("roleAssignments", new ArmRequestException(400, "PrincipalNotFound", "wait"), 2);

        var outcome = await Apply(Applier(writer, waits: waits), PlanFor(Nothing));
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(2, waits.Count(w => w == TimeSpan.FromSeconds(15)));

        var existing = new FakeWriter().Fail("roleAssignments", new ArmRequestException(409, "RoleAssignmentExists", "there"));
        Assert.True((await Apply(Applier(existing), PlanFor(Nothing))).Succeeded);
    }

    [Fact]
    public async Task The_same_role_always_has_the_same_assignment_name()
    {
        var first = new FakeWriter();
        var second = new FakeWriter();

        await Apply(Applier(first), PlanFor(Nothing));
        await Apply(Applier(second), PlanFor(Nothing));

        Assert.Equal(
            first.Writes.Where(w => w.Path.Contains("roleAssignments")).Select(w => w.Path),
            second.Writes.Where(w => w.Path.Contains("roleAssignments")).Select(w => w.Path));
    }

    [Fact]
    public async Task A_provider_that_never_registers_is_reported()
    {
        var reader = new FakeArm()
            .Answer("/subscriptions/sub-1/providers/Microsoft.Automation", """{"registrationState":"Registering"}""");

        var outcome = await Apply(Applier(new FakeWriter(), reader), PlanFor(Nothing));

        Assert.False(outcome.Succeeded);
        Assert.Contains("registering", outcome.Message);
    }

    [Fact]
    public async Task A_test_job_is_started_with_the_direction_and_schedule_and_its_result_line_is_read()
    {
        var writer = new FakeWriter();
        var plan = PlanFor(Nothing);
        var line = """{"Outcome":"Changed","Reason":"","Before":"F1 x1","After":"B1 x1"}""";
        var arm = new JobArm(line);

        var result = await new SetupApplier(writer, arm, new FakeRunbook(), NullLogger<SetupApplier>.Instance, (_, _) => Task.CompletedTask, () => Now)
            .RunTestAsync(plan, Subscription, "Up");

        Assert.True(result.Passed);
        Assert.Equal("Changed", result.Result);
        Assert.Equal("F1 x1", result.Before);
        Assert.Equal("B1 x1", result.After);
        var job = Assert.Single(writer.Writes);
        using var body = JsonDocument.Parse(job.Body!);
        var parameters = body.RootElement.GetProperty("properties").GetProperty("parameters");
        Assert.Equal("Up", parameters.GetProperty("Direction").GetString());
        Assert.Equal("weekday", parameters.GetProperty("Schedule").GetString());
    }

    [Theory]
    [InlineData("Completed", """{"Outcome":"Unchanged","Reason":"Already on B1","Before":"B1 x1","After":"B1 x1"}""", true)]
    [InlineData("Completed", """{"Outcome":"Skipped","Reason":"Blocked: a slot","Before":"B1 x1","After":"B1 x1"}""", false)]
    [InlineData("Completed", """{"Outcome":"Failed","Reason":"refused","Before":"","After":""}""", false)]
    [InlineData("Failed", """{"Outcome":"Changed","Reason":"","Before":"","After":""}""", false)]
    public async Task A_test_passes_only_when_the_job_completed_and_the_plan_changed_or_was_already_right(string status, string line, bool passes)
    {
        var result = await new SetupApplier(new FakeWriter(), new JobArm(line, status), new FakeRunbook(), NullLogger<SetupApplier>.Instance, (_, _) => Task.CompletedTask, () => Now)
            .RunTestAsync(PlanFor(Nothing), Subscription, "Down");

        Assert.Equal(passes, result.Passed);
    }

    [Fact]
    public async Task The_schedules_and_their_links_are_created_with_the_rest_and_switched_off()
    {
        var writer = new FakeWriter();

        var outcome = await Apply(Applier(writer), PlanFor(Nothing));

        Assert.True(outcome.Succeeded, outcome.Message);
        var parts = writer.Writes.Where(w => w.Path.Contains("/schedules/") && w.Method == HttpMethod.Put).ToList();
        Assert.Equal(2, parts.Count);
        // Azure creates a schedule switched on whatever the request says, so each is switched off.
        var switches = writer.Writes.Where(w => w.Method == HttpMethod.Patch).ToList();
        Assert.Equal(2, switches.Count);
        Assert.All(switches, w => Assert.Equal("""{"properties":{"isEnabled":false}}""", w.Body));
        using var up = JsonDocument.Parse(parts[0].Body!);
        var schedule = up.RootElement.GetProperty("properties");
        Assert.Equal(["Monday", "Friday"], schedule.GetProperty("advancedSchedule").GetProperty("weekDays").EnumerateArray().Select(d => d.GetString()));
        Assert.Equal("America/Mexico_City", schedule.GetProperty("timeZone").GetString());
        Assert.Equal("Week", schedule.GetProperty("frequency").GetString());
        Assert.StartsWith("2026-12-02T07:00:00", schedule.GetProperty("startTime").GetString());
        Assert.Contains("weekday-up", parts[0].Path);

        var links = writer.Writes.Where(w => w.Path.Contains("/jobSchedules/")).ToList();
        Assert.Equal(2, links.Count);
        using var link = JsonDocument.Parse(links[0].Body!);
        var parameters = link.RootElement.GetProperty("properties").GetProperty("parameters");
        Assert.Equal("Up", parameters.GetProperty("Direction").GetString());
        Assert.Equal("weekday", parameters.GetProperty("Schedule").GetString());
        Assert.Equal("Scale-Resources", link.RootElement.GetProperty("properties").GetProperty("runbook").GetProperty("name").GetString());
        // After the runbook is published: a link to a runbook that is not there would fail.
        Assert.True(writer.Writes.FindIndex(w => w.Path.Contains("/publish")) < writer.Writes.FindIndex(w => w.Path.Contains("/schedules/")));
    }

    [Fact]
    public async Task Switching_the_schedule_on_patches_both_parts_and_nothing_else()
    {
        var writer = new FakeWriter();

        var outcome = await Applier(writer).SwitchScheduleOnAsync(SetupConfirmation.Confirm(PlanFor(Nothing)), Subscription);

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(2, writer.Writes.Count);
        Assert.All(writer.Writes, w =>
        {
            Assert.Equal(HttpMethod.Patch, w.Method);
            Assert.Equal("""{"properties":{"isEnabled":true}}""", w.Body);
        });
        Assert.EndsWith("/schedules/weekday-up?api-version=2024-10-23", writer.Writes[0].Path);
        Assert.EndsWith("/schedules/weekday-down?api-version=2024-10-23", writer.Writes[1].Path);
    }

    [Fact]
    public async Task A_refusal_when_switching_on_is_reported_with_the_reason()
    {
        var writer = new FakeWriter().Fail("weekday-down", new ArmRequestException(403, "AuthorizationFailed", "no"));

        var outcome = await Applier(writer).SwitchScheduleOnAsync(SetupConfirmation.Confirm(PlanFor(Nothing)), Subscription);

        Assert.False(outcome.Succeeded);
        Assert.Contains("AuthorizationFailed", outcome.Message);
    }

    [Fact]
    public void The_first_start_is_the_next_time_of_day_at_least_ten_minutes_away()
    {
        var applier = Applier(new FakeWriter());

        // 18:00 UTC is 12:00 in Mexico City.
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 21, 0, 0, TimeSpan.FromHours(-6)), applier.FirstStart(new TimeOnly(21, 0), "America/Mexico_City"));
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 7, 0, 0, TimeSpan.FromHours(-6)), applier.FirstStart(new TimeOnly(7, 0), "America/Mexico_City"));
        // 12:05 is only five minutes away, so it waits for tomorrow.
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 12, 5, 0, TimeSpan.FromHours(-6)), applier.FirstStart(new TimeOnly(12, 5), "America/Mexico_City"));
        Assert.Throws<InvalidOperationException>(() => applier.FirstStart(new TimeOnly(7, 0), "Nowhere/Land"));
    }

    [Fact]
    public async Task A_failure_while_creating_the_schedule_stops_there_and_says_which_step()
    {
        var writer = new FakeWriter().Fail("jobSchedules", new ArmRequestException(409, "Conflict", "no"));

        var outcome = await Apply(Applier(writer), PlanFor(Nothing));

        Assert.False(outcome.Succeeded);
        Assert.Contains("weekday-up to Scale-Resources", outcome.Message);
        Assert.DoesNotContain(writer.Writes, w => w.Path.Contains("/schedules/weekday-down"));
    }

    // Answers a job's status and its one output line.
    private sealed class JobArm(string line, string status = "Completed") : IArmRest
    {
        public Task<JsonElement> GetAsync(SubscriptionInfo subscription, string path, CancellationToken cancellationToken = default)
        {
            var key = path.Split('?')[0];
            var json = key.Contains("/streams/")
                ? "{\"properties\":{\"streamType\":\"Output\",\"summary\":" + JsonSerializer.Serialize(line) + "}}"
                : "{\"properties\":{\"status\":\"" + status + "\"}}";
            return Task.FromResult(Sample.Json(json));
        }

        public Task<IReadOnlyList<JsonElement>> ListAsync(SubscriptionInfo subscription, string path, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<JsonElement>>([Sample.Json("""{"properties":{"jobStreamId":"stream-1"}}""")]);
    }
}

public sealed class ArmWriterTests
{
    private static ArmWriter Writer(FakeHttp http) => new(new HttpClient(http), new FakeCredentials());

    [Fact]
    public async Task A_write_carries_the_token_the_body_and_the_method()
    {
        var http = new FakeHttp((_, _) => (HttpStatusCode.OK, """{"name":"x"}"""));

        var answer = await Writer(http).SendAsync(
            Sample.First, new ArmWrite(HttpMethod.Put, "/things/x?api-version=1", """{"a":1}"""));

        var request = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal("token-1", request.Token);
        Assert.Equal("""{"a":1}""", request.Body);
        Assert.Equal("x", answer!.Value.GetProperty("name").GetString());
    }

    [Fact]
    public async Task An_empty_answer_is_null()
    {
        var http = new FakeHttp((_, _) => (HttpStatusCode.OK, ""));

        Assert.Null(await Writer(http).SendAsync(Sample.First, new ArmWrite(HttpMethod.Post, "/things/x/publish")));
    }

    [Fact]
    public async Task A_delete_is_sent_with_the_token_and_no_body()
    {
        var http = new FakeHttp((_, _) => (HttpStatusCode.OK, ""));

        await Writer(http).SendAsync(Sample.First, new ArmWrite(HttpMethod.Delete, "/things/x?api-version=1"));

        var request = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.Equal("token-1", request.Token);
        Assert.Null(request.Body);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    [InlineData("OPTIONS")]
    public async Task Only_put_patch_post_and_delete_can_be_sent(string method)
    {
        var http = new FakeHttp((_, _) => (HttpStatusCode.OK, "{}"));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            Writer(http).SendAsync(Sample.First, new ArmWrite(new HttpMethod(method), "/things")));

        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData("https://elsewhere.example.com/x")]
    [InlineData("//elsewhere.example.com/x")]
    [InlineData("things")]
    public async Task Only_a_path_on_azure_can_be_written_to(string path)
    {
        var http = new FakeHttp((_, _) => (HttpStatusCode.OK, "{}"));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            Writer(http).SendAsync(Sample.First, new ArmWrite(HttpMethod.Put, path)));

        Assert.Empty(http.Requests);
        Assert.Equal("management.azure.com", new Uri("https://management.azure.com/x").Host);
    }

    [Fact]
    public async Task Azure_errors_keep_their_status_and_code()
    {
        var http = new FakeHttp((_, _) => (HttpStatusCode.Conflict, """{"error":{"code":"RoleAssignmentExists","message":"there"}}"""));

        var error = await Assert.ThrowsAsync<ArmRequestException>(() =>
            Writer(http).SendAsync(Sample.First, new ArmWrite(HttpMethod.Put, "/things/x")));

        Assert.Equal(409, error.Status);
        Assert.Equal("RoleAssignmentExists", error.Code);
    }
}

public sealed class SetupExistingAccountTests
{
    private const string Account = "/subscriptions/sub-1/resourceGroups/my-app-rg/providers/Microsoft.Automation/automationAccounts/my-automation";

    [Fact]
    public async Task An_existing_account_gets_its_runbook_in_the_region_it_is_in()
    {
        var request = new SetupRequest(
            "sub-1", "my-app-rg", "my-app-plan",
            ["my-app"], [new SiteEntry("my-app")],
            // What the wizard sends for an account that exists: no region of its own.
            new AutomationTarget("sub-1", "my-app-rg", "my-automation", ""),
            new ScheduleRequest("weekday", true, [DayOfWeek.Monday], new TimeOnly(7, 0), new TimeOnly(21, 0), "America/Mexico_City"),
            new TierEntry("B1", "Basic", 1),
            new TierEntry("F1", "Free"));
        var state = new SetupState(true, true, "identity-1", [], """{"Version":2,"Resources":[]}""", true, false, true, [], []);
        var plan = SetupPlanner.Build(request, state);
        var writer = new FakeWriter();
        var reader = new FakeArm()
            .Answer(Account, """{"location":"westus","identity":{"principalId":"identity-1"}}""")
            .Answer($"{Account}/runbooks/Scale-Resources", """{"properties":{"state":"Published"}}""");

        var outcome = await new SetupApplier(writer, reader, new FakeRunbook(), NullLogger<SetupApplier>.Instance, (_, _) => Task.CompletedTask)
            .ApplyAsync(SetupConfirmation.Confirm(plan), Sample.First, Sample.First);

        Assert.True(outcome.Succeeded, outcome.Message);
        using var runbook = JsonDocument.Parse(writer.Writes.Single(w => w.Path == $"{Account}/runbooks/Scale-Resources?api-version=2024-10-23").Body!);
        Assert.Equal("westus", runbook.RootElement.GetProperty("location").GetString());
        using var environment = JsonDocument.Parse(writer.Writes.Single(w => w.Path.Contains("runtimeEnvironments")).Body!);
        Assert.Equal("westus", environment.RootElement.GetProperty("location").GetString());
    }
}
