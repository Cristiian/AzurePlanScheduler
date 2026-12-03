using System.Text.Json;
using Scaler.Core.Cloud;

namespace Scaler.Core.Setup;

public interface IPlanEntryEditor
{
    /// <summary>
    /// Changes the tier a plan's entry uses during hours, keeping everything else in
    /// <c>ScalerApps</c>. This changes Azure and what the schedule costs: ask first.
    /// </summary>
    Task SetDuringHoursAsync(AutomationDetails account, string planKey, TierEntry during, CancellationToken cancellationToken = default);
}

public sealed class PlanEntryEditor(IArmRest reader, IArmWriter writer) : IPlanEntryEditor
{
    private const string Api = "api-version=2024-10-23";

    public async Task SetDuringHoursAsync(AutomationDetails account, string planKey, TierEntry during, CancellationToken cancellationToken = default)
    {
        var subscription = account.Reference.Subscription;
        var path = $"{account.Reference.Id}/variables/ScalerApps?{Api}";

        // Read now: the variable is rewritten from what it holds, not from what was listed.
        var variable = await reader.GetAsync(subscription, path, cancellationToken).ConfigureAwait(false);
        var value = variable.Text("properties", "value");
        var apps = ScalerAppsFile.Parse(value.Length == 0 ? null : JsonSerializer.Deserialize<string>(value));
        if (!apps.IsUsable)
        {
            throw new InvalidOperationException(apps.Problem);
        }

        var entry = apps.Plans.FirstOrDefault(p => p.Key == planKey)
            ?? throw new InvalidOperationException("The plan is no longer in the account's list.");
        if (during.Sku.Equals(entry.Down.Sku, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The tier during and outside hours must differ.");
        }

        var json = apps.With(entry with { Up = during }).ToJson();
        await writer.SendAsync(
            subscription,
            new ArmWrite(HttpMethod.Put, path, JsonSerializer.Serialize(new
            {
                name = "ScalerApps",
                properties = new { isEncrypted = false, value = JsonSerializer.Serialize(json) },
            })),
            cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>What the schedule will make of a tier and instance count set by hand.</summary>
public static class ScheduleOutlook
{
    /// <summary>True when keeping the change means changing the entry's tier during hours.</summary>
    public static bool CanKeep(PlanEntry entry, string sku, int instances) =>
        !sku.Equals(entry.Down.Sku, StringComparison.OrdinalIgnoreCase)
        && (!sku.Equals(entry.Up.Sku, StringComparison.OrdinalIgnoreCase) || (entry.Up.Instances ?? instances) != instances);

    public static string Describe(PlanEntry entry, bool scheduleOn, string sku, int instances)
    {
        var up = entry.Up.Sku;
        var down = entry.Down.Sku;
        var when = scheduleOn ? "" : $"The schedule '{entry.Schedule}' is off now; once it is on: ";
        var then = $"on the schedule '{entry.Schedule}' ";
        if (sku.Equals(down, StringComparison.OrdinalIgnoreCase))
        {
            return $"{when}The next scale up {then}goes to {up}.";
        }

        if (sku.Equals(up, StringComparison.OrdinalIgnoreCase))
        {
            return CanKeep(entry, sku, instances)
                ? $"{when}The schedule keeps its own instance count ({entry.Up.Instances}): it is set again at the next scale up from {down}."
                : $"{when}The next scale down {then}goes to {down}.";
        }

        return when + entry.OtherTier switch
        {
            "Apply" => $"The next scale down {then}goes to {down} and the next scale up to {up}: {sku} is not kept.",
            "RestoreLater" => $"The next scale down {then}saves {sku} and goes to {down}; the next scale up restores it.",
            _ => $"The schedule '{entry.Schedule}' does not know {sku}, and with 'Skip and notify' it does nothing: the plan stays on {sku} outside hours too, and keeps costing.",
        };
    }
}

/// <summary>A plan that is on neither of the two tiers a schedule works with.</summary>
public static class OtherTierNote
{
    /// <param name="tierText">The plan's tier as the list of apps shows it, such as "B2 Basic".</param>
    public static bool Applies(string tierText, string upSku, string downSku)
    {
        var sku = Sku(tierText);
        return sku.Length > 0
            && !sku.Equals(upSku, StringComparison.OrdinalIgnoreCase)
            && !sku.Equals(downSku, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What saving a setup with these tiers means for such a plan; empty when it does not apply.</summary>
    public static string Describe(string tierText, string upSku, string downSku, string otherTier)
    {
        if (!Applies(tierText, upSku, downSku))
        {
            return "";
        }

        var sku = Sku(tierText);
        var then = otherTier switch
        {
            "Apply" => $"At its next run the schedule moves it to {upSku} or {downSku}.",
            "RestoreLater" => $"At the next scale down the schedule saves {sku} and goes to {downSku}; the next scale up restores it.",
            _ => $"With 'Skip and notify' the test runs and the schedule do nothing while it is on {sku}: scale it to {upSku} or {downSku} first, or choose another option.",
        };
        return $"The plan is on {sku} now. Saving changes only what the schedule uses; the plan stays on {sku} until it is scaled. {then}";
    }

    private static string Sku(string tierText)
    {
        var sku = tierText.Split(' ')[0];
        return sku.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ? "" : sku;
    }
}
