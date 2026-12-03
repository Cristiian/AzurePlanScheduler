using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Scaler.Core.Cloud;

public interface IAutomationReader
{
    Task<AutomationDetails> ReadAsync(AutomationRef account, CancellationToken cancellationToken = default);
}

/// <summary>Reads an Automation account: identity, runbooks, schedules, jobs and alerts.</summary>
public sealed class AutomationReader(IArmRest arm, ILogger<AutomationReader> log) : IAutomationReader
{
    private const string Api = "api-version=2023-11-01";

    /// <summary>The newest jobs, whose parameters are read one by one.</summary>
    private const int DetailedJobs = 10;

    public async Task<AutomationDetails> ReadAsync(
        AutomationRef account,
        CancellationToken cancellationToken = default)
    {
        var problems = new List<string>();
        var subscription = account.Subscription;
        var id = account.Id;

        Task<IReadOnlyList<JsonElement>> List(string path) => arm.ListAsync(subscription, path, cancellationToken);
        Task<JsonElement> Get(string path) => arm.GetAsync(subscription, path, cancellationToken);

        var identity = Try<string?>("the identity", null, async () =>
        {
            var value = (await Get($"{id}?{Api}").ConfigureAwait(false)).Text("identity", "principalId");
            return value.Length == 0 ? null : value;
        });

        var schedules = Try("schedules", [], async () =>
            (await List($"{id}/schedules?{Api}").ConfigureAwait(false)).Select(AutomationParser.Schedule).ToList());

        var runbooks = Try("runbooks", [], async () =>
            (await List($"{id}/runbooks?{Api}").ConfigureAwait(false)).Select(AutomationParser.Runbook).ToList());

        // The list leaves out each link's parameters, so every link is read.
        var links = Try("schedule links", [], async () =>
        {
            var items = await List($"{id}/jobSchedules?{Api}").ConfigureAwait(false);
            var details = await Task.WhenAll(items.Select(i =>
                Get($"{id}/jobSchedules/{Uri.EscapeDataString(AutomationParser.Link(i).Id)}?{Api}")))
                .ConfigureAwait(false);
            return details.Select(AutomationParser.Link).ToList();
        });

        var jobs = Try<List<JobInfo>?>("jobs", null, async () =>
        {
            var all = (await List($"{id}/jobs?{Api}").ConfigureAwait(false))
                .Select(AutomationParser.Job)
                .OrderByDescending(j => j.Created)
                .ToList();
            var newest = await Task.WhenAll(all.Take(DetailedJobs).Select(async job =>
            {
                var detail = await Get($"{id}/jobs/{Uri.EscapeDataString(job.Id)}?{Api}").ConfigureAwait(false);
                return job with { Parameters = AutomationParser.Job(detail).Parameters };
            })).ConfigureAwait(false);
            return newest.Concat(all.Skip(DetailedJobs)).ToList();
        });

        var alerts = Try("alerts", [], async () =>
        {
            var root = $"/subscriptions/{account.Account.SubscriptionId}/providers/Microsoft.Insights";
            // Only the newer version says whether an address is verified; the older one still
            // reads the groups if the newer one goes away.
            IReadOnlyList<JsonElement> read;
            try
            {
                read = await List($"{root}/actionGroups?api-version=2026-03-01-preview").ConfigureAwait(false);
            }
            catch (ArmRequestException)
            {
                read = await List($"{root}/actionGroups?api-version=2023-01-01").ConfigureAwait(false);
            }

            var groups = read.Select(AutomationParser.ActionGroup).ToDictionary(g => g.Id, g => g.Emails, StringComparer.OrdinalIgnoreCase);
            var waiting = read.Select(AutomationParser.Unverified).ToDictionary(g => g.Id, g => g.Emails, StringComparer.OrdinalIgnoreCase);
            return (await List($"{root}/metricAlerts?api-version=2018-03-01").ConfigureAwait(false))
                .Select(rule => AutomationParser.Alert(rule, id, groups, waiting))
                .OfType<AlertInfo>()
                .ToList();
        });

        // A missing variable is not a problem: the account just manages nothing yet.
        var managed = Try<IReadOnlyList<Setup.ManagedPlan>>("the list of managed apps", [], async () =>
        {
            try
            {
                var variable = await Get($"{id}/variables/ScalerApps?{Api}").ConfigureAwait(false);
                var value = variable.Text("properties", "value");
                var text = value.Length == 0 ? null : JsonSerializer.Deserialize<string>(value);
                return Setup.ScalerAppsFile.Managed(text);
            }
            catch (ArmRequestException error) when (error.Status == 404)
            {
                return [];
            }
            catch (JsonException)
            {
                return [];
            }
        });

        await Task.WhenAll(identity, schedules, runbooks, links, jobs, alerts, managed).ConfigureAwait(false);

        return new AutomationDetails(
            account,
            await identity,
            await schedules,
            await links,
            await runbooks,
            await jobs ?? [],
            await alerts,
            [.. problems.Order()])
        {
            JobsRead = await jobs is not null,
            Managed = await managed,
        };

        async Task<T> Try<T>(string what, T otherwise, Func<Task<T>> read)
        {
            try
            {
                return await read().ConfigureAwait(false);
            }
            catch (Exception error) when (CloudErrors.IsExpected(error))
            {
                log.LogWarning(error, "Could not read {What} of {Account}", what, account.Account.Name);
                lock (problems)
                {
                    problems.Add($"{account.Account.Name}: {what} could not be read: {CloudErrors.Explain(error)}");
                }

                return otherwise;
            }
        }
    }
}
