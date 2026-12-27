using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.Reolink.Api;

internal static class ReolinkJson
{
    public static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    public static int? Number(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<int>(out var number)
            ? number
            : null;

    public static bool? Flag(JsonNode? node) => Number(node) switch
    {
        1 => true,
        0 => false,
        _ => null,
    };
}
