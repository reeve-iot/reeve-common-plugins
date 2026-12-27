using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.BambuLab.Protocol;

internal static class BambuJson
{
    public static JsonNode? Child(JsonNode? node, string name) => node is JsonObject o ? o[name] : null;

    public static JsonNode? Child(JsonNode? node, string first, string second) => Child(Child(node, first), second);

    public static JsonNode? Child(JsonNode? node, string first, string second, string third) =>
        Child(Child(node, first, second), third);

    public static IEnumerable<JsonObject> Objects(JsonNode? node) =>
        node is JsonArray array ? array.OfType<JsonObject>() : [];

    public static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    public static string? NonEmptyText(JsonNode? node) => Text(node) is { Length: > 0 } text ? text : null;

    public static double? Number(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        var text = value.GetValueKind() switch
        {
            JsonValueKind.Number => value.ToJsonString(),
            JsonValueKind.String => value.GetValue<string>(),
            _ => null,
        };

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
               && double.IsFinite(number)
            ? number
            : null;
    }

    public static int? Integer(JsonNode? node) =>
        Number(node) is { } number && number is >= int.MinValue and <= int.MaxValue && Math.Floor(number) == number
            ? (int)number
            : null;

    public static int? IntegerIn(JsonNode? node, int minimum, int maximum) =>
        Integer(node) is { } value && value >= minimum && value <= maximum ? value : null;
}
