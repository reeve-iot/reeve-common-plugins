using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.UniFiProtect.Protocol;

internal static class ProtectJson
{
    public static string? Text(this JsonObject source, string name)
        => source[name] is JsonValue value && value.GetValueKind() == JsonValueKind.String
            ? value.GetValue<string>()
            : null;

    public static bool? Flag(this JsonObject source, string name)
        => source[name] is JsonValue value
            ? value.GetValueKind() switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            }
            : null;

    public static double? Number(this JsonObject source, string name)
        => source[name] is JsonValue value && value.GetValueKind() == JsonValueKind.Number
           && value.TryGetValue<double>(out var number) && double.IsFinite(number)
            ? number
            : null;

    public static JsonObject? Child(this JsonObject source, string name) => source[name] as JsonObject;

    public static bool IsPresent(this JsonObject source, string name)
        => source[name] is { } node && node.GetValueKind() != JsonValueKind.Null;

    public static IReadOnlyList<string> Texts(this JsonObject source, string name)
        => source[name] is JsonArray array
            ? array.OfType<JsonValue>()
                .Where(value => value.GetValueKind() == JsonValueKind.String)
                .Select(value => value.GetValue<string>())
                .ToList()
            : [];

    public static DateTimeOffset? UnixMilliseconds(this JsonObject source, string name)
        => source.Number(name) is { } milliseconds and > 0 and < 253_402_300_800_000
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds)
            : null;

    public static void MergeInto(JsonObject target, JsonObject change)
    {
        foreach (var (name, value) in change)
        {
            if (value is JsonObject changedChild && target[name] is JsonObject existingChild)
            {
                MergeInto(existingChild, changedChild);
            }
            else
            {
                target[name] = value?.DeepClone();
            }
        }
    }
}
