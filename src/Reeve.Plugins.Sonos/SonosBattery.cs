using System.Globalization;

namespace Reeve.Plugins.Sonos;

internal sealed record SonosBattery(int? Level, string? PowerSource)
{
    internal const string StatusPath = "/status/batterystatus";
    internal const string OnBattery = "BATTERY";

    public bool? Charging => PowerSource is null ? null : PowerSource != OnBattery;

    public static SonosBattery? TryParse(string xml)
    {
        if (SonosXml.TryParse(xml) is not { } doc) return null;
        var status = doc.Root?.Element("LocalBatteryStatus");
        if (status is null) return null;

        var data = status.Elements("Data")
            .Where(d => d.Attribute("name") is not null)
            .GroupBy(d => (string)d.Attribute("name")!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last().Value.Trim(), StringComparer.Ordinal);
        if (data.Count == 0) return null;

        int? level = data.TryGetValue("Level", out var text)
            && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed is >= 0 and <= 100
                ? parsed
                : null;
        var powerSource = data.TryGetValue("PowerSource", out var source) && source.Length is > 0 and <= 64 ? source : null;
        return new SonosBattery(level, powerSource);
    }
}
