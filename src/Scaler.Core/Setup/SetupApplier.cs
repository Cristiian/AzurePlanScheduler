using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Scaler.Core.Cloud;

namespace Scaler.Core.Setup;

/// <summary>
/// The person's yes to a setup plan. The applier takes only this, so nothing changes in
/// Azure unless a review was shown and accepted. Create it only after that click.
/// </summary>
public sealed class SetupConfirmation
{
    private SetupConfirmation(SetupPlan plan) => Plan = plan;

    public SetupPlan Plan { get; }

    public static SetupConfirmation Confirm(SetupPlan plan) =>
        plan.CanApply
            ? new SetupConfirmation(plan)
            : throw new InvalidOperationException("A plan with blockers cannot be confirmed.");
}

public enum StepStatus
{
    Running,
    Done,
    Failed,
}

public sealed record SetupProgress(SetupChange Change, StepStatus Status, string Message = "");

public sealed record SetupOutcome(bool Succeeded, string Message);

/// <summary>What one test job did.</summary>
public sealed record TestOutcome(
    string Direction,
    bool Passed,
    string Status,
    string Result,
    string Before,
    string After,
    string Reason);

/// <summary>The runbook that ships with the app.</summary>
public interface IRunbookSource
{
    string Read();
}

public sealed class EmbeddedRunbook : IRunbookSource
{
    public string Read()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Scale-Resources.ps1")
            ?? throw new InvalidOperationException("The runbook is not part of this build.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}

/// <summary>
/// Writes a confirmed setup plan to Azure, one step at a time, and stops at the first
/// step that fails. Every call names the subscription it belongs to.
/// </summary>
public sealed class SetupApplier(
    IArmWriter writer,
    IArmRest reader,
    IRunbookSource runbook,
    ILogger<SetupApplier> log,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    Func<DateTimeOffset>? now = null)
{
    private const string Api = "api-version=2024-10-23";
    private const string RoleApi = "api-version=2022-04-01";

    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.UtcNow);

    public async Task<SetupOutcome> ApplyAsync(
        SetupConfirmation confirmation,
        SubscriptionInfo planSubscription,
        SubscriptionInfo automationSubscription,
        IProgress<SetupProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var plan = confirmation.Plan;
        var request = plan.Request;
        var account = request.Automation;
        var accountId = AccountId(account);
        string? principalId = null;

        // An existing account carries its own region: the runtime and the runbook go there.
        var location = account.Location;

        foreach (var change in plan.Now)
        {
            if (change.State == ChangeState.Exists && change.Kind != ChangeKind.AutomationAccount)
            {
                continue;
            }

            progress?.Report(new SetupProgress(change, StepStatus.Running));
            try
            {
                switch (change.Kind)
                {
                    case ChangeKind.RegisterProvider:
                        await RegisterProviderAsync(automationSubscription, cancellationToken).ConfigureAwait(false);
                        break;
                    case ChangeKind.AutomationAccount:
                        if (change.State == ChangeState.Create)
                        {
                            await Put(automationSubscription, $"{accountId}?api-version=2023-11-01", new
                            {
                                location = account.Location,
                                identity = new { type = "SystemAssigned" },
                                properties = new { sku = new { name = "Basic" } },
                            }, cancellationToken).ConfigureAwait(false);
                        }

                        var read = await ReadAccountAsync(automationSubscription, accountId, cancellationToken).ConfigureAwait(false);
                        principalId = read.PrincipalId;
                        if (location.Length == 0)
                        {
                            location = read.Location;
                        }

                        break;
                    case ChangeKind.Role:
                        await AssignRoleAsync(
                            planSubscription, change, principalId ?? throw NoIdentity(), cancellationToken).ConfigureAwait(false);
                        break;
                    case ChangeKind.AppsVariable:
                        await PutVariableAsync(automationSubscription, accountId, "ScalerApps", plan.AppsJson, cancellationToken).ConfigureAwait(false);
                        break;
                    case ChangeKind.StateVariable:
                        await PutVariableAsync(automationSubscription, accountId, "ScalerState", "{}", cancellationToken).ConfigureAwait(false);
                        break;
                    case ChangeKind.RuntimeEnvironment:
                        await Put(automationSubscription, $"{accountId}/runtimeEnvironments/{SetupPlanner.RuntimeEnvironment}?{Api}", new
                        {
                            name = SetupPlanner.RuntimeEnvironment,
                            location,
                            properties = new
                            {
                                runtime = new { language = "PowerShell", version = "7.6" },
                                defaultPackages = new { Az = "15.1.0" },
                            },
                        }, cancellationToken).ConfigureAwait(false);
                        break;
                    case ChangeKind.Runbook:
                        await PublishRunbookAsync(automationSubscription, accountId, location, cancellationToken).ConfigureAwait(false);
                        break;
                    case ChangeKind.Schedule:
                        await CreateSchedulePartAsync(automationSubscription, accountId, request.Schedule, change, cancellationToken).ConfigureAwait(false);
                        break;
                    case ChangeKind.ScheduleLink:
                        await CreateLinkAsync(automationSubscription, accountId, request.Schedule, change, cancellationToken).ConfigureAwait(false);
                        break;
                    case ChangeKind.ScheduleOff:
                        foreach (var part in new[] { $"{change.Reference}-up", $"{change.Reference}-down" })
                        {
                            try
                            {
                                await writer.SendAsync(
                                    automationSubscription,
                                    new ArmWrite(HttpMethod.Patch, $"{accountId}/schedules/{Uri.EscapeDataString(part)}?{Api}", "{\"properties\":{\"isEnabled\":false}}"),
                                    cancellationToken).ConfigureAwait(false);
                            }
                            catch (ArmRequestException error) when (error.Status == 404)
                            {
                                // Not there: nothing to switch off.
                            }
                        }

                        break;
                    default:
                        throw new InvalidOperationException($"{change.Kind} is not a step before the tests.");
                }

                progress?.Report(new SetupProgress(change, StepStatus.Done));
            }
            catch (Exception error) when (CloudErrors.IsExpected(error) || error is InvalidOperationException)
            {
                log.LogWarning(error, "Setup stopped at {Step}", change.Target);
                var message = Say(error);
                progress?.Report(new SetupProgress(change, StepStatus.Failed, message));
                return new SetupOutcome(false, $"{change.Target}: {message}");
            }
        }

        return new SetupOutcome(true, "");
    }

    /// <summary>
    /// Starts the runbook once in a direction and reads what it printed. This really scales
    /// the plan, so the review says so before it happens.
    /// </summary>
    public async Task<TestOutcome> RunTestAsync(
        SetupPlan plan,
        SubscriptionInfo automationSubscription,
        string direction,
        CancellationToken cancellationToken = default)
    {
        var accountId = AccountId(plan.Request.Automation);
        var id = Guid.NewGuid().ToString();
        await Put(automationSubscription, $"{accountId}/jobs/{id}?{Api}", new
        {
            properties = new
            {
                runbook = new { name = SetupPlanner.RunbookName },
                parameters = new Dictionary<string, string>
                {
                    ["Direction"] = direction,
                    ["Schedule"] = plan.Request.Schedule.Name,
                },
            },
        }, cancellationToken).ConfigureAwait(false);

        var status = "";
        for (var attempt = 0; attempt < 60; attempt++)
        {
            await _delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            var job = await reader.GetAsync(automationSubscription, $"{accountId}/jobs/{id}?{Api}", cancellationToken).ConfigureAwait(false);
            status = job.Text("properties", "status");
            if (status is "Completed" or "Failed" or "Stopped" or "Suspended")
            {
                break;
            }
        }

        var lines = new List<JsonElement>();
        var errors = new List<string>();
        foreach (var stream in await reader.ListAsync(automationSubscription, $"{accountId}/jobs/{id}/streams?{Api}", cancellationToken).ConfigureAwait(false))
        {
            var streamId = stream.Text("properties", "jobStreamId");
            var detail = await reader.GetAsync(automationSubscription, $"{accountId}/jobs/{id}/streams/{streamId}?{Api}", cancellationToken).ConfigureAwait(false);
            var summary = detail.Text("properties", "summary");
            var type = detail.Text("properties", "streamType");
            if (type == "Output" && TryObject(summary) is { } line)
            {
                lines.Add(line);
            }
            else if (type is "Error" or "Exception")
            {
                errors.Add(summary);
            }
        }

        var result = lines.FirstOrDefault();
        var outcome = result.ValueKind == JsonValueKind.Object ? result.Text("Outcome") : "";
        var reason = result.ValueKind == JsonValueKind.Object ? result.Text("Reason") : string.Join(" ", errors);
        return new TestOutcome(
            direction,
            status == "Completed" && outcome is "Changed" or "Unchanged",
            status,
            outcome,
            result.ValueKind == JsonValueKind.Object ? result.Text("Before") : "",
            result.ValueKind == JsonValueKind.Object ? result.Text("After") : "",
            reason);
    }

    /// <summary>
    /// Switches the schedule on, once the tests have passed. The schedule and its links were
    /// created switched off with the other changes, so nothing could run before the tests.
    /// </summary>
    public async Task<SetupOutcome> SwitchScheduleOnAsync(
        SetupConfirmation confirmation,
        SubscriptionInfo automationSubscription,
        CancellationToken cancellationToken = default)
    {
        var plan = confirmation.Plan;
        var accountId = AccountId(plan.Request.Automation);
        var name = plan.Request.Schedule.Name;
        try
        {
            foreach (var part in new[] { $"{name}-up", $"{name}-down" })
            {
                await writer.SendAsync(
                    automationSubscription,
                    new ArmWrite(HttpMethod.Patch, $"{accountId}/schedules/{Uri.EscapeDataString(part)}?{Api}", "{\"properties\":{\"isEnabled\":true}}"),
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (CloudErrors.IsExpected(error) || error is InvalidOperationException)
        {
            log.LogWarning(error, "Switching the schedule on failed");
            return new SetupOutcome(false, $"{name}: {Say(error)}");
        }

        return new SetupOutcome(true, "");
    }

    // A schedule is created switched off, and switched on only after the tests pass.
    private Task CreateSchedulePartAsync(
        SubscriptionInfo subscription,
        string accountId,
        ScheduleRequest request,
        SetupChange change,
        CancellationToken cancellationToken)
    {
        var time = change.Detail == "Up" ? request.UpTime : request.DownTime;
        return Put(subscription, $"{accountId}/schedules/{change.Reference}?{Api}", new
        {
            name = change.Reference,
            properties = new
            {
                startTime = ScheduleTimes.Format(FirstStart(time, request.TimeZone)),
                frequency = "Week",
                interval = 1,
                timeZone = request.TimeZone,
                isEnabled = false,
                advancedSchedule = new { weekDays = request.Days.Select(d => d.ToString()).ToArray() },
            },
        }, cancellationToken);
    }

    private Task CreateLinkAsync(
        SubscriptionInfo subscription,
        string accountId,
        ScheduleRequest request,
        SetupChange change,
        CancellationToken cancellationToken) =>
        Put(subscription, $"{accountId}/jobSchedules/{Guid.NewGuid()}?{Api}", new
        {
            properties = new
            {
                schedule = new { name = change.Reference },
                runbook = new { name = SetupPlanner.RunbookName },
                parameters = new Dictionary<string, string>
                {
                    ["Direction"] = change.Detail,
                    ["Schedule"] = request.Name,
                },
            },
        }, cancellationToken);

    /// <summary>The next time of day in the schedule's zone that is at least ten minutes away.</summary>
    public DateTimeOffset FirstStart(TimeOnly time, string timeZone) => ScheduleTimes.FirstStart(_now(), time, timeZone);

    /// <summary>What to tell the person: Azure's own words for a refused write, since they say why.</summary>
    private static string Say(Exception error) =>
        error is ArmRequestException or InvalidOperationException ? error.Message : CloudErrors.Explain(error);

    private static string AccountId(AutomationTarget account) =>
        $"/subscriptions/{account.SubscriptionId}/resourceGroups/{account.ResourceGroup}"
        + $"/providers/Microsoft.Automation/automationAccounts/{account.Name}";

    private static InvalidOperationException NoIdentity() =>
        new("The Automation account has no identity to give a role to.");

    private static JsonElement? TryObject(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task RegisterProviderAsync(SubscriptionInfo subscription, CancellationToken cancellationToken)
    {
        var path = $"/subscriptions/{subscription.Id}/providers/Microsoft.Automation";
        await writer.SendAsync(
            subscription,
            new ArmWrite(HttpMethod.Post, $"{path}/register?api-version=2021-04-01"),
            cancellationToken).ConfigureAwait(false);

        for (var attempt = 0; attempt < 24; attempt++)
        {
            var state = (await reader.GetAsync(subscription, $"{path}?api-version=2021-04-01", cancellationToken).ConfigureAwait(false))
                .Text("registrationState");
            if (string.Equals(state, "Registered", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            await _delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException("Microsoft.Automation is still registering. Try again in a minute.");
    }

    private async Task<(string PrincipalId, string Location)> ReadAccountAsync(
        SubscriptionInfo subscription,
        string accountId,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            var account = await reader.GetAsync(subscription, $"{accountId}?api-version=2023-11-01", cancellationToken).ConfigureAwait(false);
            var principal = account.Text("identity", "principalId");
            if (principal.Length > 0)
            {
                return (principal, account.Text("location"));
            }

            await _delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException("The Automation account has no managed identity. Turn it on and run the setup again.");
    }

    private async Task AssignRoleAsync(
        SubscriptionInfo subscription,
        SetupChange change,
        string principalId,
        CancellationToken cancellationToken)
    {
        // The same role for the same identity and scope always has the same ID, so repeating is harmless.
        var name = new Guid(MD5.HashData(Encoding.UTF8.GetBytes($"{change.Reference}|{principalId}|{change.Detail}".ToLowerInvariant())));
        var path = $"{change.Reference}/providers/Microsoft.Authorization/roleAssignments/{name}?{RoleApi}";
        var body = JsonSerializer.Serialize(new
        {
            properties = new
            {
                roleDefinitionId = $"/subscriptions/{subscription.Id}/providers/Microsoft.Authorization/roleDefinitions/{change.Detail}",
                principalId,
                principalType = "ServicePrincipal",
            },
        });

        // A new identity can take a while to be known to role assignment.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await writer.SendAsync(subscription, new ArmWrite(HttpMethod.Put, path, body), cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (ArmRequestException error) when (error.Code == "RoleAssignmentExists")
            {
                return;
            }
            catch (ArmRequestException error) when (error.Code == "PrincipalNotFound" && attempt < 5)
            {
                await _delay(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private Task PutVariableAsync(SubscriptionInfo subscription, string accountId, string name, string value, CancellationToken cancellationToken) =>
        // The API expects the value JSON-encoded: a string variable is a quoted string.
        Put(subscription, $"{accountId}/variables/{name}?{Api}", new
        {
            name,
            properties = new { isEncrypted = false, value = JsonSerializer.Serialize(value) },
        }, cancellationToken);

    private async Task PublishRunbookAsync(
        SubscriptionInfo subscription,
        string accountId,
        string location,
        CancellationToken cancellationToken)
    {
        var path = $"{accountId}/runbooks/{SetupPlanner.RunbookName}";

        // A new runtime environment may need a moment before a runbook can use it.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await Put(subscription, $"{path}?{Api}", new
                {
                    location,
                    properties = new
                    {
                        runbookType = "PowerShell",
                        runtimeEnvironment = SetupPlanner.RuntimeEnvironment,
                        logProgress = false,
                        logVerbose = false,
                        draft = new { },
                    },
                }, cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (ArmRequestException) when (attempt < 5)
            {
                await _delay(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
            }
        }

        await writer.SendAsync(
            subscription,
            new ArmWrite(HttpMethod.Put, $"{path}/draft/content?{Api}", runbook.Read(), "text/powershell"),
            cancellationToken).ConfigureAwait(false);
        await writer.SendAsync(subscription, new ArmWrite(HttpMethod.Post, $"{path}/publish?{Api}"), cancellationToken).ConfigureAwait(false);

        for (var attempt = 0; attempt < 20; attempt++)
        {
            var state = (await reader.GetAsync(subscription, $"{path}?{Api}", cancellationToken).ConfigureAwait(false))
                .Text("properties", "state");
            if (state == "Published")
            {
                return;
            }

            await _delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException("The runbook did not reach the Published state.");
    }

    private Task Put(SubscriptionInfo subscription, string path, object body, CancellationToken cancellationToken) =>
        writer.SendAsync(subscription, new ArmWrite(HttpMethod.Put, path, JsonSerializer.Serialize(body)), cancellationToken);
}
