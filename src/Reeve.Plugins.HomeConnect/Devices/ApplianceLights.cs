using System.Collections.Frozen;
using System.Globalization;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Plugins.HomeConnect.Devices;

internal sealed record LightKind(string Id, string Name, string PowerKey, string BrightnessKey, int MinBrightness, bool HasColor = false);

internal static class ApplianceLights
{
    public const string ColorKey = "BSH.Common.Setting.AmbientLightColor";
    public const string CustomColorKey = "BSH.Common.Setting.AmbientLightCustomColor";
    public const string CustomColor = "BSH.Common.EnumType.AmbientLightColor.CustomColor";

    private const string Infix = ":light:";

    private static readonly IReadOnlyList<LightKind> Kinds =
    [
        new("internal", "interior light", "Refrigeration.Common.Setting.Light.Internal.Power",
            "Refrigeration.Common.Setting.Light.Internal.Brightness", 1),
        new("external", "exterior light", "Refrigeration.Common.Setting.Light.External.Power",
            "Refrigeration.Common.Setting.Light.External.Brightness", 1),
        new("functional", "light", "Cooking.Common.Setting.Lighting", "Cooking.Common.Setting.LightingBrightness", 10),
        new("ambient", "ambient light", "BSH.Common.Setting.AmbientLightEnabled",
            "BSH.Common.Setting.AmbientLightBrightness", 10, HasColor: true),
    ];

    private static readonly FrozenSet<string> SettingKeys =
        Kinds.SelectMany(kind => new[] { kind.PowerKey, kind.BrightnessKey }).Append(CustomColorKey).ToFrozenSet(StringComparer.Ordinal);

    public static bool IsLightSetting(string key) => SettingKeys.Contains(key);

    public static IEnumerable<LightKind> Of(ApplianceSnapshot snapshot)
        => Kinds.Where(kind => snapshot.Settings.ContainsKey(kind.PowerKey));

    public static LightKind? Find(ApplianceSnapshot snapshot, string sourceId)
        => Of(snapshot).FirstOrDefault(kind => SourceId(snapshot, kind) == sourceId);

    public static string SourceId(ApplianceSnapshot snapshot, LightKind kind) => $"{snapshot.Info.Id}{Infix}{kind.Id}";

    public static bool HasColor(ApplianceSnapshot snapshot, LightKind kind)
        => kind.HasColor && snapshot.Settings.ContainsKey(ColorKey) && snapshot.Settings.ContainsKey(CustomColorKey);

    public static ColorValue? Color(ApplianceSnapshot snapshot, LightKind kind)
        => HasColor(snapshot, kind) && snapshot.Settings[ColorKey].Text == CustomColor
           && snapshot.Settings[CustomColorKey].Text is { Length: 7 } hex && hex[0] == '#'
           && int.TryParse(hex.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb)
            ? new ColorValue((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)
            : null;

    public static int? Brightness(ApplianceSnapshot snapshot, LightKind kind)
    {
        if (Color(snapshot, kind) is { } color)
        {
            return (int)Math.Round(Math.Max(color.Red, Math.Max(color.Green, color.Blue)) / 255.0 * 100);
        }

        return snapshot.Settings.GetValueOrDefault(kind.BrightnessKey)?.Number is { } percent and >= 0 and <= 100
            ? (int)Math.Round(percent)
            : null;
    }

    public static string Hex(ColorValue color, double? brightness)
    {
        var strongest = Math.Max(color.Red, Math.Max(color.Green, color.Blue));
        var scale = brightness is { } percent && strongest > 0 ? percent / 100 * 255 / strongest : 1;
        return string.Create(CultureInfo.InvariantCulture,
            $"#{Scaled(color.Red, scale):x2}{Scaled(color.Green, scale):x2}{Scaled(color.Blue, scale):x2}");
    }

    private static byte Scaled(byte part, double scale) => (byte)Math.Clamp(Math.Round(part * scale), 0, 255);
}
