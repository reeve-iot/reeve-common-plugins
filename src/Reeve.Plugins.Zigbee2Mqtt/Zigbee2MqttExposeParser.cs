using System.Text.Json;
using static Reeve.Plugins.Zigbee2Mqtt.Zigbee2MqttJsonReader;
using FlatExpose = Reeve.Plugins.Zigbee2Mqtt.Zigbee2MqttPlugin.FlatExpose;

namespace Reeve.Plugins.Zigbee2Mqtt;

internal static class Zigbee2MqttExposeParser
{
    internal const int MaxExposesPerDevice = 1024;

    private static readonly string[] BinaryValueKeys = ["value_on", "value_off", "value_toggle"];

    internal static void ParseFlatExposesRecursive(JsonElement element, List<FlatExpose> result)
    {
        if (result.Count >= MaxExposesPerDevice)
        {
            return;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                ParseFlatExposesRecursive(item, result);
            }
            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (element.TryGetProperty("features", out var features) && features.ValueKind == JsonValueKind.Array)
        {
            foreach (var feature in features.EnumerateArray())
            {
                ParseFlatExposesRecursive(feature, result);
            }
        }

        var property = TryReadString(element, "property") ?? TryReadString(element, "name");
        if (string.IsNullOrWhiteSpace(property))
        {
            return;
        }

        var type = TryReadString(element, "type");
        var label = TryReadString(element, "label") ?? BuildDisplayName(property);
        var access = TryReadInt32(element, "access") ?? 0;
        var unit = TryReadString(element, "unit");

        var endpoint = TryReadString(element, "endpoint");

        var min = TryReadFiniteDouble(element, "value_min");
        var max = TryReadFiniteDouble(element, "value_max");
        var step = TryReadFiniteDouble(element, "value_step");

        var values = ParseAllowedValues(element);

        result.Add(new FlatExpose
        {
            Type = type,
            Name = TryReadString(element, "name"),
            Property = property,
            Endpoint = endpoint,
            Label = label,
            Access = access,
            Unit = unit,
            Min = min,
            Max = max,
            Step = step,
            Values = values
        });
    }

    internal static string BuildDisplayName(string name)
    {
        var parts = NormalizeKey(name).Split(['-', '_', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(' ', parts.Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
    }

    private static string NormalizeKey(string name) =>
        name.Trim().ToLowerInvariant();

    private static List<string>? ParseAllowedValues(JsonElement element)
    {
        var values = element.TryGetProperty("values", out var valuesEl) && valuesEl.ValueKind == JsonValueKind.Array
            ? ReadValuesArray(valuesEl)
            : ReadBinaryValues(element);

        return values.Count > 0 ? values : null;
    }

    private static List<string> ReadValuesArray(JsonElement valuesEl)
    {
        var values = new List<string>();
        foreach (var v in valuesEl.EnumerateArray())
        {
            var s = v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString();
            if (!string.IsNullOrWhiteSpace(s))
            {
                values.Add(s);
            }
        }

        return values;
    }

    private static List<string> ReadBinaryValues(JsonElement element)
    {
        var values = new List<string>();
        foreach (var key in BinaryValueKeys)
        {
            var s = TryReadString(element, key);
            if (!string.IsNullOrWhiteSpace(s))
            {
                values.Add(s);
            }
        }

        return values;
    }
}
