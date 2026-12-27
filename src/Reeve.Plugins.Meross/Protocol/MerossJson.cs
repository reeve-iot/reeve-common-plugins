using System.Globalization;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.Meross.Protocol;

internal static class MerossJson
{
    public static IEnumerable<JsonObject> Items(JsonNode? node) => node switch
    {
        JsonObject single => [single],
        JsonArray many => many.OfType<JsonObject>(),
        _ => [],
    };

    public static JsonObject? Child(this JsonObject? parent, string key) => parent?[key] as JsonObject;

    public static double? Number(this JsonObject? parent, string key) => Number(parent?[key]);

    public static double? Number(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<double>(out var number))
        {
            return double.IsFinite(number) ? number : null;
        }

        return value.TryGetValue<string>(out var text)
               && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
               && double.IsFinite(parsed)
            ? parsed
            : null;
    }

    public static int? Integer(this JsonObject? parent, string key) =>
        parent.Number(key) is { } number && double.IsInteger(number) && Math.Abs(number) <= int.MaxValue
            ? (int)number
            : null;

    public static string? Text(this JsonObject? parent, string key) =>
        parent?[key] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
            ? text
            : null;

    public static JsonObject? ByChannel(JsonNode? node, int channel) =>
        Items(node).FirstOrDefault(item => (item.Integer(MerossKeys.Channel) ?? 0) == channel);

    public static JsonObject? ById(IEnumerable<JsonObject> items, string id) =>
        items.FirstOrDefault(item => string.Equals(item.Text(MerossKeys.Id), id, StringComparison.OrdinalIgnoreCase));
}
