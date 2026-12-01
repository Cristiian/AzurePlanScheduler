using System.Globalization;
using System.Text.Json;

namespace Scaler.Core.Cloud;

/// <summary>Reads Azure answers without failing on a missing or unexpected field.</summary>
internal static class Json
{
    public static JsonElement? Find(this JsonElement element, params string[] path)
    {
        foreach (var name in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out element))
            {
                return null;
            }
        }

        return element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : element;
    }

    public static string Text(this JsonElement element, params string[] path) =>
        element.Find(path) is { ValueKind: JsonValueKind.String } value ? value.GetString()! : "";

    public static bool? Flag(this JsonElement element, params string[] path) =>
        element.Find(path)?.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };

    public static long? Number(this JsonElement element, params string[] path) =>
        element.Find(path) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number)
            ? number
            : null;

    public static DateTimeOffset? Time(this JsonElement element, params string[] path) =>
        DateTimeOffset.TryParse(
            element.Text(path),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out var time)
            ? time
            : null;

    public static IEnumerable<JsonElement> Items(this JsonElement element, params string[] path) =>
        element.Find(path) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];
}
