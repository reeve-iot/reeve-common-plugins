using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.Zigbee2Mqtt;

internal static class Zigbee2MqttColor
{
    public static string MemberKey(string colorProperty, string member) => $"{colorProperty}.{member}";

    public static string Property(string memberKey)
    {
        var dot = memberKey.LastIndexOf('.');
        return dot < 0 ? memberKey : memberKey[..dot];
    }

    public static ColorValue? FromState(JsonElement color, string? colorMode, byte? white, byte? warmWhite, byte? coldWhite)
    {
        if (color.ValueKind != JsonValueKind.Object)
            return null;

        if (Number(color, "r") is { } r && Number(color, "g") is { } g && Number(color, "b") is { } b)
            return new ColorValue(Byte(r), Byte(g), Byte(b), White: white, WarmWhite: warmWhite, ColdWhite: coldWhite);

        var hue = Number(color, "hue");
        var saturation = Number(color, "saturation");
        var x = Number(color, "x");
        var y = Number(color, "y");

        if (hue is { } h && saturation is { } s && (string.Equals(colorMode, "hs", StringComparison.OrdinalIgnoreCase) || x is null || y is null))
        {
            var (red, green, blue) = ColorSpace.FromHueSaturation(h, s);
            return new ColorValue(red, green, blue, ColorModel.HueSaturation, Hue: h, Saturation: s,
                White: white, WarmWhite: warmWhite, ColdWhite: coldWhite);
        }

        if (x is { } cx && y is { } cy)
        {
            var (red, green, blue) = ColorSpace.FromXy(cx, cy);
            return new ColorValue(red, green, blue, ColorModel.Xy, X: cx, Y: cy,
                White: white, WarmWhite: warmWhite, ColdWhite: coldWhite);
        }

        return null;
    }

    private static double? Number(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

    private static byte Byte(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);
}
