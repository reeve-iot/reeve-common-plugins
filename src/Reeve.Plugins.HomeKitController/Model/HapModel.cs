using System.Globalization;
using System.Text.Json;

namespace Reeve.Plugins.HomeKitController.Model;

internal readonly record struct HapCharacteristicId(long Aid, long Iid)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Aid}.{Iid}");
}

internal enum HapValueKind
{
    Null,
    Bool,
    Number,
    Text,
}

internal readonly record struct HapValue(HapValueKind Kind, double Number, string? Text)
{
    public static readonly HapValue Null = new(HapValueKind.Null, 0, null);

    public static HapValue Of(bool value) => new(HapValueKind.Bool, value ? 1 : 0, null);

    public static HapValue Of(double value) => new(HapValueKind.Number, value, null);

    public static HapValue Of(string value) => new(HapValueKind.Text, 0, value);

    public static HapValue FromJson(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.True => Of(true),
        JsonValueKind.False => Of(false),
        JsonValueKind.Number when element.TryGetDouble(out var number) => Of(number),
        JsonValueKind.String => Of(element.GetString()!),
        _ => Null,
    };

    public bool? AsBool() => Kind switch
    {
        HapValueKind.Bool or HapValueKind.Number => Number != 0,
        _ => null,
    };

    public double? AsNumber() => Kind is HapValueKind.Bool or HapValueKind.Number && double.IsFinite(Number) ? Number : null;

    public int? AsInt() => AsNumber() is { } number ? (int)Math.Round(number, MidpointRounding.AwayFromZero) : null;

    public void WriteTo(Utf8JsonWriter writer)
    {
        switch (Kind)
        {
            case HapValueKind.Bool:
                writer.WriteBooleanValue(Number != 0);
                break;
            case HapValueKind.Number when double.IsInteger(Number) && Math.Abs(Number) < 1e15:
                writer.WriteNumberValue((long)Number);
                break;
            case HapValueKind.Number:
                writer.WriteNumberValue(Number);
                break;
            case HapValueKind.Text:
                writer.WriteStringValue(Text);
                break;
            default:
                writer.WriteNullValue();
                break;
        }
    }
}

internal sealed record HapCharacteristic(
    long Aid,
    long Iid,
    string Type,
    string Format,
    bool Readable,
    bool Writable,
    bool Notifies,
    double? MinValue,
    double? MaxValue,
    double? MinStep,
    string? Unit,
    IReadOnlyList<int>? ValidValues,
    HapValue InitialValue)
{
    public HapCharacteristicId Id => new(Aid, Iid);

    public bool Allows(int value) => ValidValues is null || ValidValues.Contains(value);

    public HapValue ToWire(double value)
    {
        if (Format == "bool")
        {
            return HapValue.Of(value != 0);
        }

        if (MinValue is { } min && value < min)
        {
            value = min;
        }

        if (MaxValue is { } max && value > max)
        {
            value = max;
        }

        if (MinStep is { } step and > 0)
        {
            var origin = MinValue ?? 0;
            var steps = Math.Round((value - origin) / step, MidpointRounding.AwayFromZero);
            if (MaxValue is { } limit && origin + steps * step > limit)
            {
                steps = Math.Floor((limit - origin) / step);
            }

            value = Math.Round(origin + steps * step, 6);
        }

        return HapValue.Of(Format == "float" ? value : Math.Round(value, MidpointRounding.AwayFromZero));
    }
}

internal sealed record HapService(long Aid, long Iid, string Type, bool Primary, IReadOnlyList<HapCharacteristic> Characteristics)
{
    public HapCharacteristic? Find(string type)
    {
        foreach (var characteristic in Characteristics)
        {
            if (characteristic.Type == type)
            {
                return characteristic;
            }
        }

        return null;
    }
}

internal sealed record HapAccessory(long Aid, IReadOnlyList<HapService> Services)
{
    public HapService? Find(string type)
    {
        foreach (var service in Services)
        {
            if (service.Type == type)
            {
                return service;
            }
        }

        return null;
    }
}

internal static class HapUuid
{
    private const string BaseSuffix = "-0000-1000-8000-0026BB765291";

    public static string Normalize(string type)
    {
        var upper = type.Trim().ToUpperInvariant();
        if (upper.Length == 36 && upper.EndsWith(BaseSuffix, StringComparison.Ordinal))
        {
            upper = upper[..8];
        }

        if (upper.Length <= 8)
        {
            var trimmed = upper.TrimStart('0');
            return trimmed.Length == 0 ? "0" : trimmed;
        }

        return upper;
    }
}

internal static class HapAccessoryDatabase
{
    public static IReadOnlyList<HapAccessory> Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json);
            using var document = JsonDocument.ParseValue(ref reader);
            var accessories = new List<HapAccessory>();
            foreach (var accessory in document.RootElement.GetProperty("accessories").EnumerateArray())
            {
                var aid = accessory.GetProperty("aid").GetInt64();
                var services = new List<HapService>();
                foreach (var service in accessory.GetProperty("services").EnumerateArray())
                {
                    services.Add(ParseService(aid, service));
                }

                accessories.Add(new HapAccessory(aid, services));
            }

            return accessories;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new Protocol.HapProtocolException("The accessory sent an attribute database that could not be read.", ex);
        }
    }

    private static HapService ParseService(long aid, JsonElement service)
    {
        var characteristics = new List<HapCharacteristic>();
        foreach (var characteristic in service.GetProperty("characteristics").EnumerateArray())
        {
            characteristics.Add(ParseCharacteristic(aid, characteristic));
        }

        return new HapService(
            aid,
            service.GetProperty("iid").GetInt64(),
            HapUuid.Normalize(service.GetProperty("type").GetString()!),
            service.TryGetProperty("primary", out var primary) && primary.ValueKind == JsonValueKind.True,
            characteristics);
    }

    private static HapCharacteristic ParseCharacteristic(long aid, JsonElement characteristic)
    {
        var perms = new HashSet<string>(StringComparer.Ordinal);
        if (characteristic.TryGetProperty("perms", out var permsElement) && permsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var perm in permsElement.EnumerateArray())
            {
                perms.Add(perm.GetString() ?? string.Empty);
            }
        }

        List<int>? validValues = null;
        if (characteristic.TryGetProperty("valid-values", out var valid) && valid.ValueKind == JsonValueKind.Array)
        {
            validValues = [];
            foreach (var entry in valid.EnumerateArray())
            {
                if (entry.TryGetInt32(out var number))
                {
                    validValues.Add(number);
                }
            }
        }

        return new HapCharacteristic(
            aid,
            characteristic.GetProperty("iid").GetInt64(),
            HapUuid.Normalize(characteristic.GetProperty("type").GetString()!),
            characteristic.TryGetProperty("format", out var format) ? format.GetString() ?? string.Empty : string.Empty,
            perms.Contains("pr"),
            perms.Contains("pw"),
            perms.Contains("ev"),
            Number(characteristic, "minValue"),
            Number(characteristic, "maxValue"),
            Number(characteristic, "minStep"),
            characteristic.TryGetProperty("unit", out var unit) ? unit.GetString() : null,
            validValues,
            characteristic.TryGetProperty("value", out var value) ? HapValue.FromJson(value) : HapValue.Null);
    }

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
            ? number
            : null;
}
