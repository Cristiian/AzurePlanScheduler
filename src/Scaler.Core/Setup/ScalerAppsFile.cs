using System.Text.Json;
using System.Text.Json.Nodes;

namespace Scaler.Core.Setup;

/// <summary>What the Automation variable <c>ScalerApps</c> holds.</summary>
public enum ScalerAppsKind
{
    /// <summary>No variable, or an empty one.</summary>
    Empty,

    /// <summary>The version 2 format described in <c>ui-draft/DESIGN.md</c>.</summary>
    Version2,

    /// <summary>The list of apps that runbook version 1 reads. Version 2 never reads it.</summary>
    Version1,

    /// <summary>Not JSON, or a version this app does not know.</summary>
    Invalid,
}

public sealed record SiteEntry(string Name, bool AlwaysOn = true);

/// <param name="Instances">Only for the tier used during hours; null leaves the count alone.</param>
public sealed record TierEntry(string Sku, string Tier, int? Instances = null);

/// <summary>One App Service plan in <c>ScalerApps</c>, with every app on it.</summary>
public sealed record PlanEntry(
    string Schedule,
    string OtherTier,
    string SubscriptionId,
    string ResourceGroup,
    string Plan,
    IReadOnlyList<SiteEntry> Sites,
    TierEntry Up,
    TierEntry Down)
{
    public const string Type = "AppServicePlan";

    public string Key => $"{SubscriptionId}/{ResourceGroup}/{Plan}".ToLowerInvariant();
}

/// <summary>A plan that an Automation account's <c>ScalerApps</c> variable lists.</summary>
/// <param name="Version">1 for the list of apps of runbook version 1, 2 for the version 2 format.</param>
/// <param name="Schedule">The schedule of a version 2 entry; empty for version 1, which has no schedule names.</param>
/// <param name="Entry">The version 2 entry, with its tiers and apps; null for version 1.</param>
public sealed record ManagedPlan(string Key, string Schedule, int Version, PlanEntry? Entry);

/// <summary>
/// The <c>ScalerApps</c> variable, read and written the way runbook version 2 expects.
/// Resources of a type this app does not know are kept as they are, so adding a plan
/// never loses what someone else put there.
/// </summary>
public sealed class ScalerAppsFile
{
    private readonly JsonObject root;

    private ScalerAppsFile(ScalerAppsKind kind, string problem, JsonObject root)
    {
        Kind = kind;
        Problem = problem;
        this.root = root;
    }

    public ScalerAppsKind Kind { get; }

    /// <summary>Why the variable cannot be used; empty when it can.</summary>
    public string Problem { get; }

    public bool IsUsable => Kind is ScalerAppsKind.Empty or ScalerAppsKind.Version2;

    public IEnumerable<PlanEntry> Plans => Resources
        .Where(r => r is JsonObject o && Text(o, "Type") == PlanEntry.Type)
        .Select(r => ReadPlan((JsonObject)r!));

    private JsonArray Resources => root["Resources"] as JsonArray ?? [];

    public static ScalerAppsFile Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new ScalerAppsFile(ScalerAppsKind.Empty, "", NewRoot());
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return Unusable(ScalerAppsKind.Invalid, "The variable is not valid JSON.");
        }

        const string Old = "The variable holds the version 1 list of apps, which runbook version 2 does not read. "
            + "It is replaced when production moves to version 2.";
        if (node is JsonArray)
        {
            return Unusable(ScalerAppsKind.Version1, Old);
        }

        if (node is not JsonObject obj)
        {
            return Unusable(ScalerAppsKind.Invalid, "The variable is not a JSON object.");
        }

        if (obj["Version"] is null)
        {
            return Unusable(ScalerAppsKind.Version1, Old);
        }

        if (obj["Version"]?.GetValueKind() != JsonValueKind.Number || (int?)obj["Version"] != 2)
        {
            return Unusable(ScalerAppsKind.Invalid, $"The variable is version {obj["Version"]}; this app writes version 2.");
        }

        return obj["Resources"] is not null and not JsonArray
            ? Unusable(ScalerAppsKind.Invalid, "'Resources' is not a list.")
            : new ScalerAppsFile(ScalerAppsKind.Version2, "", obj);
    }

    /// <summary>The plans a variable lists, in either format. Anything unreadable lists none.</summary>
    public static IReadOnlyList<ManagedPlan> Managed(string? text)
    {
        var file = Parse(text);
        if (file.Kind == ScalerAppsKind.Version2)
        {
            return [.. file.Plans.Select(p => new ManagedPlan(p.Key, p.Schedule, 2, p))];
        }

        if (file.Kind != ScalerAppsKind.Version1 || text is null)
        {
            return [];
        }

        try
        {
            return [.. (JsonNode.Parse(text) as JsonArray ?? [])
                .OfType<JsonObject>()
                .Select(o => $"{Text(o, "SubscriptionId")}/{Text(o, "ResourceGroup")}/{Text(o, "Plan")}".ToLowerInvariant())
                .Where(k => k.Count(c => c == '/') == 2 && !k.Contains("//", StringComparison.Ordinal) && !k.EndsWith('/'))
                .Distinct()
                .Select(k => new ManagedPlan(k, "", 1, null))];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public PlanEntry? Find(string subscriptionId, string resourceGroup, string plan)
    {
        var key = $"{subscriptionId}/{resourceGroup}/{plan}".ToLowerInvariant();
        return Plans.FirstOrDefault(p => p.Key == key);
    }

    /// <summary>A copy with the plan added, or replaced when it is already listed.</summary>
    public ScalerAppsFile With(PlanEntry entry)
    {
        if (!IsUsable)
        {
            throw new InvalidOperationException(Problem);
        }

        var copy = (JsonObject)JsonNode.Parse(root.ToJsonString())!;
        copy["Version"] = 2;
        var resources = copy["Resources"] as JsonArray ?? [];
        copy["Resources"] = resources;

        var node = Write(entry);
        var at = resources.ToList().FindIndex(r =>
            r is JsonObject o && Text(o, "Type") == PlanEntry.Type && ReadPlan(o).Key == entry.Key);
        if (at >= 0)
        {
            resources[at] = node;
        }
        else
        {
            resources.Add(node);
        }

        return new ScalerAppsFile(ScalerAppsKind.Version2, "", copy);
    }

    /// <summary>A copy without the plan; everything else, including unknown types, stays.</summary>
    public ScalerAppsFile Without(string key)
    {
        if (!IsUsable)
        {
            throw new InvalidOperationException(Problem);
        }

        var copy = (JsonObject)JsonNode.Parse(root.ToJsonString())!;
        copy["Version"] = 2;
        var resources = copy["Resources"] as JsonArray ?? [];
        copy["Resources"] = resources;
        for (var i = resources.Count - 1; i >= 0; i--)
        {
            if (resources[i] is JsonObject o && Text(o, "Type") == PlanEntry.Type && ReadPlan(o).Key == key.ToLowerInvariant())
            {
                resources.RemoveAt(i);
            }
        }

        return new ScalerAppsFile(ScalerAppsKind.Version2, "", copy);
    }

    public string ToJson() => root.ToJsonString();

    private static ScalerAppsFile Unusable(ScalerAppsKind kind, string problem) => new(kind, problem, NewRoot());

    private static JsonObject NewRoot() => new() { ["Version"] = 2, ["Resources"] = new JsonArray() };

    private static string Text(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static PlanEntry ReadPlan(JsonObject o) => new(
        Text(o, "Schedule"),
        Text(o, "OtherTier") is { Length: > 0 } tier ? tier : "Skip",
        Text(o, "SubscriptionId"),
        Text(o, "ResourceGroup"),
        Text(o, "Plan"),
        [.. (o["Sites"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(s => new SiteEntry(Text(s, "Name"), s["AlwaysOn"]?.GetValueKind() != JsonValueKind.False))],
        ReadTier(o["Up"] as JsonObject),
        ReadTier(o["Down"] as JsonObject));

    private static TierEntry ReadTier(JsonObject? o) =>
        o is null
            ? new TierEntry("", "")
            : new TierEntry(Text(o, "Sku"), Text(o, "Tier"), o["Instances"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null);

    private static JsonObject Write(PlanEntry e)
    {
        var up = new JsonObject { ["Sku"] = e.Up.Sku, ["Tier"] = e.Up.Tier };
        if (e.Up.Instances is { } instances)
        {
            up["Instances"] = instances;
        }

        return new JsonObject
        {
            ["Type"] = PlanEntry.Type,
            ["Schedule"] = e.Schedule,
            ["OtherTier"] = e.OtherTier,
            ["SubscriptionId"] = e.SubscriptionId,
            ["ResourceGroup"] = e.ResourceGroup,
            ["Plan"] = e.Plan,
            ["Sites"] = new JsonArray([.. e.Sites.Select(s => (JsonNode)new JsonObject { ["Name"] = s.Name, ["AlwaysOn"] = s.AlwaysOn })]),
            ["Up"] = up,
            ["Down"] = new JsonObject { ["Sku"] = e.Down.Sku, ["Tier"] = e.Down.Tier },
        };
    }
}
