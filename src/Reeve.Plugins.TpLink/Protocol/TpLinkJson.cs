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
            using var document = JsonDocument.Parse(utf8.ToArray(), Strict);
            ReadEveryText(document.RootElement);
            if (JsonObject.Create(document.RootElement.Clone()) is { } parsed)
            {
                return parsed;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new TpLinkDamagedReplyException("The device's answer is not complete JSON.", ex);
        }

        throw new TpLinkDamagedReplyException("The device's answer is not a JSON object.");
    }

    private static void ReadEveryText(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                element.GetString();
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    ReadEveryText(item);
                }

                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    _ = property.Name;
                    ReadEveryText(property.Value);
                }

                break;
        }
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
