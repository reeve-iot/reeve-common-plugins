using System.Text.Json;

namespace Reeve.Plugins.Zigbee2Mqtt;

internal static class Zigbee2MqttJsonReader
{
    internal static string? TryReadString(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return prop.GetString();
    }

    internal static int? TryReadInt32(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName, out var prop)
        && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var value)
            ? value
            : null;

    internal static double? TryReadFiniteDouble(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName, out var prop)
        && prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var value) && double.IsFinite(value)
            ? value
            : null;
}
