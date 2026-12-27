using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.TpLink.Protocol;

internal static class TpLinkJson
{
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 32 };

    public static JsonObject Parse(ReadOnlySpan<byte> utf8)
    {
        try
        {
            if (JsonNode.Parse(utf8, documentOptions: Strict) is JsonObject parsed)
            {
                return parsed;
            }
        }
        catch (JsonException ex)
        {
            throw new TpLinkDamagedReplyException("The device's answer is not complete JSON.", ex);
        }

        throw new TpLinkDamagedReplyException("The device's answer is not a JSON object.");
    }

    public static byte[] Bytes(JsonObject message) => Encoding.UTF8.GetBytes(message.ToJsonString());

    public static JsonObject? Child(this JsonObject? from, string name) => from?[name] as JsonObject;

    public static IEnumerable<JsonObject> Items(this JsonObject? from, string name) =>
        (from?[name] as JsonArray)?.OfType<JsonObject>() ?? [];

    public static double? Number(this JsonObject? from, string name) => NumberOf(from?[name]);

    public static double? NumberOf(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<double>(out var number) && double.IsFinite(number)
            ? number
            : null;

    public static int? Integer(this JsonObject? from, string name) =>
        from.Number(name) is >= int.MinValue and <= int.MaxValue and var number && number == Math.Truncate(number) ? (int)number : null;

    public static string? Text(this JsonObject? from, string name) =>
        from?[name] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    public static bool? Flag(this JsonObject? from, string name) => from?[name] switch
    {
        JsonValue value when value.TryGetValue<bool>(out var flag) => flag,
        JsonValue value when NumberOf(value) is { } number => number != 0,
        _ => null,
    };

    public static string? Base64Text(this JsonObject? from, string name)
    {
        if (from.Text(name) is not { } encoded)
        {
            return null;
        }

        var bytes = new byte[encoded.Length];
        return Convert.TryFromBase64String(encoded, bytes, out var written) && written > 0
            ? Encoding.UTF8.GetString(bytes, 0, written)
            : null;
    }
}
