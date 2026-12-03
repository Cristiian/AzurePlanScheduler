using System.Text.Json;
using System.Text.Json.Nodes;
using Scaler.Core.Cloud;

namespace Scaler.Core.Setup;

/// <summary>Which job results an alert sends.</summary>
public enum AlertResults
{
    Failures,
    All,

    /// <summary>A choice made outside the app; it is left as it is unless another is picked.</summary>
    Other,
}

public sealed record AlertSettings(bool Enabled, AlertResults Results, IReadOnlyList<string> Recipients);

public static class AlertRules
{
    public static AlertSettings Of(AlertInfo alert) => new(alert.Enabled, ResultsOf(alert.Statuses), alert.Recipients);

    public static AlertResults ResultsOf(IReadOnlyList<string> statuses) =>
        statuses.Count == 0 || statuses.Contains("*") ? AlertResults.All
        : statuses.Count == 1 && statuses[0].Equals("Failed", StringComparison.OrdinalIgnoreCase) ? AlertResults.Failures
        : AlertResults.Other;

    /// <summary>Addresses separated by commas, semicolons or new lines.</summary>
    public static IReadOnlyList<string> Addresses(string text) =>
        [.. text.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    public static string? Problem(AlertSettings next)
    {
        if (next.Recipients.Count == 0)
        {
            return "Enter at least one email address.";
        }

        var bad = next.Recipients.FirstOrDefault(a =>
        {
            var at = a.IndexOf('@');
            return at < 1 || at != a.LastIndexOf('@') || !a[(at + 1)..].Contains('.') || a.Any(char.IsWhiteSpace) || a.EndsWith('.');
        });
        return bad is null ? null : $"'{bad}' is not an email address.";
    }

    /// <summary>How an address gets verified, as Microsoft's page on action groups describes it.</summary>
    public const string HowToVerify =
        "Azure emails each new address a one-time code, which must be entered within 30 minutes. "
        + "If it expired, open the action group in the Azure portal and press Resend.";

    public static string Waiting(IReadOnlyList<string> addresses) =>
        $"{string.Join(", ", addresses)} {(addresses.Count == 1 ? "is" : "are")} not verified yet, and get{(addresses.Count == 1 ? "s" : "")} neither alerts nor test emails. {HowToVerify}";

    public static string Name(AlertResults results) => results switch
    {
        AlertResults.Failures => "Failures only",
        AlertResults.All => "All results",
        _ => "As set outside the app",
    };

    public static IReadOnlyList<string> Changes(AlertSettings old, AlertSettings next)
    {
        var changes = new List<string>();
        if (old.Enabled != next.Enabled)
        {
            changes.Add($"Alert: {(old.Enabled ? "On" : "Off")} → {(next.Enabled ? "On" : "Off")}");
        }

        if (old.Results != next.Results)
        {
            changes.Add($"Job results: {Name(old.Results)} → {Name(next.Results)}");
        }

        if (!SameAddresses(old.Recipients, next.Recipients))
        {
            changes.Add($"Recipients: {(old.Recipients.Count == 0 ? "None" : string.Join(", ", old.Recipients))} → {string.Join(", ", next.Recipients)}");
        }

        return changes;
    }

    public static bool SameAddresses(IReadOnlyList<string> left, IReadOnlyList<string> right) =>
        left.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(right);
}

public interface IAlertEditor
{
    /// <summary>The other metric alerts that notify the same action group, so their emails change too.</summary>
    Task<IReadOnlyList<string>> SharedWithAsync(AutomationDetails account, AlertInfo alert, CancellationToken cancellationToken = default);

    /// <summary>Writes only what differs. This changes Azure: ask first.</summary>
    Task SaveAsync(AutomationDetails account, AlertInfo alert, AlertSettings next, CancellationToken cancellationToken = default);

    /// <summary>Makes the backup alert of an account and its action group. This changes Azure: ask first.</summary>
    Task CreateAsync(AutomationDetails account, AlertSettings settings, CancellationToken cancellationToken = default);

    /// <summary>Asks Azure to send its test notification to the recipients. It sends email: ask first.</summary>
    Task TestEmailAsync(AutomationDetails account, AlertInfo alert, CancellationToken cancellationToken = default);
}

public sealed class AlertEditor(IArmRest reader, IArmWriter writer) : IAlertEditor
{
    private const string RuleApi = "api-version=2018-03-01";
    private const string GroupApi = "api-version=2023-01-01";

    public static string RuleName(AutomationDetails account) => $"{account.Reference.Account.Name}-jobs";

    public static string GroupName(AutomationDetails account) => $"{account.Reference.Account.Name}-alerts";

    public async Task<IReadOnlyList<string>> SharedWithAsync(AutomationDetails account, AlertInfo alert, CancellationToken cancellationToken = default)
    {
        if (alert.ActionGroups.Count != 1)
        {
            return [];
        }

        var rules = await reader.ListAsync(
            account.Reference.Subscription,
            $"/subscriptions/{account.Reference.Account.SubscriptionId}/providers/Microsoft.Insights/metricAlerts?{RuleApi}",
            cancellationToken).ConfigureAwait(false);
        return [.. rules
            .Where(r => !r.Text("id").Equals(alert.Id, StringComparison.OrdinalIgnoreCase)
                        && r.Items("properties", "actions").Any(a => a.Text("actionGroupId").Equals(alert.ActionGroups[0], StringComparison.OrdinalIgnoreCase)))
            .Select(r => r.Text("name"))];
    }

    public async Task SaveAsync(AutomationDetails account, AlertInfo alert, AlertSettings next, CancellationToken cancellationToken = default)
    {
        if (AlertRules.Problem(next) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        var subscription = account.Reference.Subscription;
        var old = AlertRules.Of(alert);

        // Recipients first: an alert switched on then already writes to the right people.
        if (!AlertRules.SameAddresses(old.Recipients, next.Recipients))
        {
            await SetRecipientsAsync(subscription, OnlyGroup(alert), next.Recipients, cancellationToken).ConfigureAwait(false);
        }

        var properties = new JsonObject();
        if (old.Results != next.Results && next.Results != AlertResults.Other)
        {
            properties["criteria"] = await CriteriaAsync(subscription, alert, next.Results, cancellationToken).ConfigureAwait(false);
        }

        if (old.Enabled != next.Enabled)
        {
            properties["enabled"] = next.Enabled;
        }

        if (properties.Count > 0)
        {
            await writer.SendAsync(
                subscription,
                new ArmWrite(HttpMethod.Patch, $"{alert.Id}?{RuleApi}", new JsonObject { ["properties"] = properties }.ToJsonString()),
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task CreateAsync(AutomationDetails account, AlertSettings settings, CancellationToken cancellationToken = default)
    {
        if (AlertRules.Problem(settings) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        var subscription = account.Reference.Subscription;
        var root = $"/subscriptions/{account.Reference.Account.SubscriptionId}";
        var group = $"{root}/resourceGroups/{account.Reference.Account.ResourceGroup}/providers/Microsoft.Insights";
        var groupId = $"{group}/actionGroups/{GroupName(account)}";
        var ruleId = $"{group}/metricAlerts/{RuleName(account)}";

        // Neither is overwritten: one that is there may notify other things.
        foreach (var (path, what) in new[] { ($"{groupId}?{GroupApi}", $"action group {GroupName(account)}"), ($"{ruleId}?{RuleApi}", $"alert rule {RuleName(account)}") })
        {
            try
            {
                await reader.GetAsync(subscription, path, cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException($"The {what} already exists. It is not overwritten.");
            }
            catch (ArmRequestException error) when (error.Status == 404)
            {
            }
        }

        await writer.SendAsync(
            subscription,
            new ArmWrite(HttpMethod.Post, $"{root}/providers/Microsoft.Insights/register?api-version=2021-04-01"),
            cancellationToken).ConfigureAwait(false);
        await writer.SendAsync(
            subscription,
            new ArmWrite(HttpMethod.Put, $"{groupId}?{GroupApi}", JsonSerializer.Serialize(new
            {
                location = "Global",
                properties = new
                {
                    groupShortName = "AzScaler",
                    enabled = true,
                    emailReceivers = settings.Recipients.Select((address, i) => new { name = $"email{i + 1}", emailAddress = address, useCommonAlertSchema = false }),
                },
            })),
            cancellationToken).ConfigureAwait(false);
        await writer.SendAsync(
            subscription,
            new ArmWrite(HttpMethod.Put, $"{ruleId}?{RuleApi}", JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["location"] = "global",
                ["properties"] = new
                {
                    severity = 2,
                    enabled = settings.Enabled,
                    scopes = new[] { account.Reference.Id },
                    evaluationFrequency = "PT5M",
                    windowSize = "PT5M",
                    criteria = new Dictionary<string, object>
                    {
                        ["odata.type"] = "Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria",
                        ["allOf"] = new[]
                        {
                            new
                            {
                                criterionType = "StaticThresholdCriterion",
                                name = "Metric1",
                                metricNamespace = "Microsoft.Automation/automationAccounts",
                                metricName = "TotalJob",
                                @operator = "GreaterThanOrEqual",
                                threshold = 1,
                                timeAggregation = "Total",
                                // A new account has no metric data yet.
                                skipMetricValidation = true,
                                dimensions = new[]
                                {
                                    new { name = "Runbook", @operator = "Include", values = new[] { "*" } },
                                    new { name = "Status", @operator = "Include", values = new[] { settings.Results == AlertResults.All ? "*" : "Failed" } },
                                },
                            },
                        },
                    },
                    actions = new[] { new { actionGroupId = groupId } },
                },
            })),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task TestEmailAsync(AutomationDetails account, AlertInfo alert, CancellationToken cancellationToken = default)
    {
        var subscription = account.Reference.Subscription;
        var groupId = OnlyGroup(alert);

        // The receivers exactly as the group holds them now, names included.
        var group = await reader.GetAsync(subscription, $"{groupId}?{GroupApi}", cancellationToken).ConfigureAwait(false);
        var receivers = group.Items("properties", "emailReceivers")
            .Select(r => new
            {
                name = r.Text("name"),
                emailAddress = r.Text("emailAddress"),
                useCommonAlertSchema = r.Flag("useCommonAlertSchema") ?? false,
            })
            .Where(r => r.emailAddress.Length > 0)
            .ToList();
        if (receivers.Count == 0)
        {
            throw new InvalidOperationException("The alert has no email recipient.");
        }

        // Azure refuses an address that is not verified, with a message that does not say so.
        receivers.RemoveAll(r => alert.Unverified.Contains(r.emailAddress, StringComparer.OrdinalIgnoreCase));
        if (receivers.Count == 0)
        {
            throw new InvalidOperationException(AlertRules.Waiting(alert.Unverified));
        }

        await writer.SendAsync(
            subscription,
            new ArmWrite(HttpMethod.Post, $"{groupId}/createNotifications?{GroupApi}", JsonSerializer.Serialize(new
            {
                alertType = "metricstaticthreshold",
                emailReceivers = receivers,
            })),
            cancellationToken).ConfigureAwait(false);
    }

    private static string OnlyGroup(AlertInfo alert) => alert.ActionGroups.Count == 1
        ? alert.ActionGroups[0]
        : throw new InvalidOperationException($"The alert {alert.Name} notifies {alert.ActionGroups.Count} action groups. Change its recipients in the portal.");

    // The group is written back as it was read, with only its email receivers changed.
    private async Task SetRecipientsAsync(SubscriptionInfo subscription, string groupId, IReadOnlyList<string> addresses, CancellationToken cancellationToken)
    {
        var read = await reader.GetAsync(subscription, $"{groupId}?{GroupApi}", cancellationToken).ConfigureAwait(false);
        var group = JsonNode.Parse(read.GetRawText())!.AsObject();
        var properties = group["properties"]!.AsObject();
        var before = (properties["emailReceivers"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var receivers = new JsonArray();
        var number = 0;
        foreach (var address in addresses)
        {
            var kept = before.FirstOrDefault(r => string.Equals((string?)r["emailAddress"], address, StringComparison.OrdinalIgnoreCase));
            var receiver = kept is null
                ? new JsonObject { ["emailAddress"] = address, ["useCommonAlertSchema"] = false }
                : (JsonObject)JsonNode.Parse(kept.ToJsonString())!;
            receiver.Remove("status");
            if (kept is null)
            {
                // Names must be unique within the group.
                string name;
                do
                {
                    name = $"email{++number}";
                }
                while (before.Any(r => (string?)r["name"] == name));

                receiver["name"] = name;
            }

            receivers.Add(receiver);
        }

        properties["emailReceivers"] = receivers;
        var body = new JsonObject { ["location"] = (string?)group["location"] ?? "Global", ["properties"] = JsonNode.Parse(properties.ToJsonString()) };
        if (group["tags"] is { } tags)
        {
            body["tags"] = JsonNode.Parse(tags.ToJsonString());
        }

        await writer.SendAsync(subscription, new ArmWrite(HttpMethod.Put, $"{groupId}?{GroupApi}", body.ToJsonString()), cancellationToken).ConfigureAwait(false);
    }

    // The rule's own criteria, with only the job results it filters on changed.
    private async Task<JsonNode> CriteriaAsync(SubscriptionInfo subscription, AlertInfo alert, AlertResults results, CancellationToken cancellationToken)
    {
        var rule = await reader.GetAsync(subscription, $"{alert.Id}?{RuleApi}", cancellationToken).ConfigureAwait(false);
        var criteria = JsonNode.Parse((rule.Find("properties", "criteria") ?? throw new InvalidOperationException("The alert's condition could not be read.")).GetRawText())!;
        var value = results == AlertResults.All ? "*" : "Failed";
        var changed = false;
        foreach (var condition in (criteria["allOf"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var dimensions = condition["dimensions"] as JsonArray ?? [];
            condition["dimensions"] = dimensions;
            var status = dimensions.OfType<JsonObject>().FirstOrDefault(d => (string?)d["name"] == "Status");
            if (status is null)
            {
                status = new JsonObject { ["name"] = "Status", ["operator"] = "Include" };
                dimensions.Add(status);
            }

            status["operator"] = "Include";
            status["values"] = new JsonArray(value);
            changed = true;
        }

        return changed ? criteria : throw new InvalidOperationException("The alert has no condition the app can change.");
    }
}
