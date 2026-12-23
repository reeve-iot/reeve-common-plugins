using System.Globalization;
using System.Text.Json;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.HaMqttDiscovery;

internal static class HaStateIngest
{
    public const string RedKey = "color_r";
    public const string GreenKey = "color_g";
    public const string BlueKey = "color_b";

    /// <summary>
    /// The most state keys kept for one device; keys a device adds beyond it are dropped. It leaves room for one key
    /// per component a device may have, plus the extra keys of JSON states and colours.
    /// </summary>
    public const int MaxStateKeys = 2 * HaDeviceRegistry.MaxComponentsPerDevice;

    public static bool Apply(
        HaDeviceRegistry.StateSubscriptionEntry entry, string payload, IDictionary<string, string> state, ISet<string>? reported)
    {
        switch (entry.Read)
        {
            case HaStateRead.MergeJson:
                MergeJson(entry, payload, state, reported);
                return true;
            case HaStateRead.JsonLight:
                return JsonLight(entry, payload, state, reported);
            case HaStateRead.Percent:
                return Percent(entry, payload, state, reported);
            case HaStateRead.Valve:
                return Valve(entry, payload, state, reported);
            case HaStateRead.Color:
                return Render(entry, payload, out var color) && CommaColor(entry.ColorFormat, color, state, reported);
            default:
                if (entry.StateKey is null || !Render(entry, payload, out var value))
                    return false;
                if (entry.Binary is { } binary)
                {
                    if (Binary(binary, value) is not { } onOff)
                        return false;
                    value = onOff;
                }
                if (entry.Tokens is { } tokens)
                {
                    if (!tokens.TryMap(HaStateValues.Text(value), out var token))
                        return false;
                    value = JsonSerializer.Serialize(token, HaJson.Default.String);
                }
                Set(state, reported, entry.StateKey, value);
                return true;
        }
    }

    private static bool Percent(HaDeviceRegistry.StateSubscriptionEntry entry, string payload, IDictionary<string, string> state, ISet<string>? reported)
    {
        if (!Render(entry, payload, out var rendered) || PercentOf(entry, HaStateValues.Text(rendered)) is not { } percent)
            return false;
        Set(state, reported, entry.StateKey!, percent.ToString(CultureInfo.InvariantCulture));
        return true;
    }

    private static int? PercentOf(HaDeviceRegistry.StateSubscriptionEntry entry, string text) =>
        entry.Scale is { } scale && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
            ? scale.ToPercent(number)
            : null;

    private static bool Valve(HaDeviceRegistry.StateSubscriptionEntry entry, string payload, IDictionary<string, string> state, ISet<string>? reported)
    {
        if (!Render(entry, payload, out var rendered))
            return false;
        var (movement, position) = ValveParts(HaStateValues.Text(rendered));
        var saysClosed = IsAnyOf(movement, entry.Binary!.Off);
        var percent = PercentOf(entry, position) ?? (saysClosed && entry.Scale is not null ? 0 : null);
        var isOpen = percent is { } reportedPosition ? reportedPosition > 0
            : IsAnyOf(movement, entry.Binary.On, "opening", "closing") ? true
            : saysClosed ? false
            : (bool?)null;
        if (isOpen is null)
            return false;
        Set(state, reported, entry.StateKey!, isOpen.Value ? "true" : "false");
        if (percent is { } value)
            Set(state, reported, "position", value.ToString(CultureInfo.InvariantCulture));
        return true;
    }

    private static (string Movement, string Position) ValveParts(string text)
    {
        if (!text.StartsWith('{'))
            return (text, text);
        try
        {
            using var doc = JsonDocument.Parse(text);
            string Field(string name) => doc.RootElement.TryGetProperty(name, out var value) ? value.ToString() : string.Empty;
            return (Field("state"), Field("position"));
        }
        catch (JsonException)
        {
            return (text, text);
        }
    }

    private static bool IsAnyOf(string text, params string[] values) => values.Contains(text, StringComparer.OrdinalIgnoreCase);

    private static string? Binary(HaDeviceRegistry.HaBinaryPayloads payloads, string rendered)
    {
        var text = HaStateValues.Text(rendered);
        if (string.Equals(text, payloads.On, StringComparison.OrdinalIgnoreCase))
            return "true";
        if (string.Equals(text, payloads.Off, StringComparison.OrdinalIgnoreCase))
            return "false";
        return null;
    }

    public static bool? Availability(HaDeviceRegistry.AvailabilitySubscriber entry, string payload)
    {
        string text;
        if (entry.Template is null)
        {
            text = payload.Trim();
        }
        else
        {
            if (!entry.Template.TryRender(payload, out var rendered) || rendered is null)
                return null;
            text = HaStateValues.Text(rendered);
        }

        if (string.Equals(text, entry.Source.PayloadAvailable, StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(text, entry.Source.PayloadNotAvailable, StringComparison.OrdinalIgnoreCase))
            return false;
        return null;
    }

    private static bool Render(HaDeviceRegistry.StateSubscriptionEntry entry, string payload, out string value)
    {
        if (entry.Template is null)
        {
            value = HaStateValues.Normalize(payload);
            return true;
        }

        var rendered = entry.Template.TryRender(payload, out var raw);
        value = raw ?? string.Empty;
        return rendered;
    }

    private static void MergeJson(HaDeviceRegistry.StateSubscriptionEntry entry, string payload, IDictionary<string, string> state, ISet<string>? reported)
    {
        var fallbackKey = entry.StateKey ?? "state";
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                    Set(state, reported, prop.Name, prop.Value.GetRawText());
            }
            else
            {
                Set(state, reported, fallbackKey, doc.RootElement.GetRawText());
            }
        }
        catch (JsonException)
        {
            Set(state, reported, fallbackKey, JsonSerializer.Serialize(payload, HaJson.Default.String));
        }
    }

    private static bool JsonLight(HaDeviceRegistry.StateSubscriptionEntry entry, string payload, IDictionary<string, string> state, ISet<string>? reported)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            return false;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.NameEquals("color_temp") && entry.ColorTempKelvin && prop.Value.TryGetDouble(out var kelvin) && kelvin > 0)
                    Set(state, reported, prop.Name, Math.Round(1_000_000.0 / kelvin).ToString(CultureInfo.InvariantCulture));
                else
                    Set(state, reported, prop.Name, prop.Value.GetRawText());
            }

            if (doc.RootElement.TryGetProperty("color", out var color) && color.ValueKind == JsonValueKind.Object
                && JsonColorToRgb(color) is { } rgb)
            {
                SetRgb(state, reported, rgb);
            }
            return true;
        }
    }

    private static (byte Red, byte Green, byte Blue)? JsonColorToRgb(JsonElement color)
    {
        if (Number(color, "r") is { } r && Number(color, "g") is { } g && Number(color, "b") is { } b)
            return (Byte(r), Byte(g), Byte(b));
        if (Number(color, "x") is { } x && Number(color, "y") is { } y)
            return ColorSpace.FromXy(x, y);
        if ((Number(color, "h") ?? Number(color, "hue")) is { } hue && (Number(color, "s") ?? Number(color, "saturation")) is { } saturation)
            return ColorSpace.FromHueSaturation(hue, saturation);
        return null;
    }

    private static bool CommaColor(HaColorFormat format, string value, IDictionary<string, string> state, ISet<string>? reported)
    {
        var text = value.Trim().Trim('"');
        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        var numbers = new double[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out numbers[i]))
                return false;
        }

        (byte Red, byte Green, byte Blue)? rgb = (format, numbers.Length) switch
        {
            (HaColorFormat.Rgb, 3) => (Byte(numbers[0]), Byte(numbers[1]), Byte(numbers[2])),
            (HaColorFormat.Xy, 2) => ColorSpace.FromXy(numbers[0], numbers[1]),
            (HaColorFormat.HueSaturation, 2) => ColorSpace.FromHueSaturation(numbers[0], numbers[1]),
            _ => null,
        };
        if (rgb is null)
            return false;

        SetRgb(state, reported, rgb.Value);
        return true;
    }

    private static void SetRgb(IDictionary<string, string> state, ISet<string>? reported, (byte Red, byte Green, byte Blue) rgb)
    {
        Set(state, reported, RedKey, rgb.Red.ToString(CultureInfo.InvariantCulture));
        Set(state, reported, GreenKey, rgb.Green.ToString(CultureInfo.InvariantCulture));
        Set(state, reported, BlueKey, rgb.Blue.ToString(CultureInfo.InvariantCulture));
    }

    private static double? Number(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

    private static byte Byte(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);

    private static void Set(IDictionary<string, string> state, ISet<string>? reported, string key, string rawJson)
    {
        if (state.Count >= MaxStateKeys && !state.ContainsKey(key))
            return;
        state[key] = rawJson;
        reported?.Add(key);
    }
}
