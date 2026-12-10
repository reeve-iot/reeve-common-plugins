using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Units;
using Reeve.PluginAuthoring.Values;
using System.Globalization;
using static Reeve.Plugins.Zigbee2Mqtt.Zigbee2MqttKeys;
using FlatExpose = Reeve.Plugins.Zigbee2Mqtt.Zigbee2MqttPlugin.FlatExpose;

namespace Reeve.Plugins.Zigbee2Mqtt;

internal static class Zigbee2MqttFeatures
{
    internal static DiscoveredEnumFeature? ConsumePowerOnBehavior(List<FlatExpose> exposes) =>
        ConsumeEnum(exposes, "power_on_behavior", "Power On Behavior", Zigbee2MqttCanonicalMaps.PowerOnBehavior)
        ?? ConsumeEnum(exposes, "power_outage_memory", "Power On Behavior", Zigbee2MqttCanonicalMaps.PowerOnBehavior);

    internal static DiscoveredEnumFeature? ConsumeSirenTone(List<FlatExpose> exposes)
    {
        var e = exposes.FirstOrDefault(e => e.Property == "melody" && !e.Consumed);
        if (e == null || e.Values == null || e.Values.Count == 0) return null;
        e.Consumed = true;
        return new DiscoveredEnumFeature(e.Property!, e.Label ?? "Tone", e.IsControllable, e.Values.ToArray());
    }

    internal static DiscoveredEnumFeature? ConsumeOpenEnum(List<FlatExpose> exposes, string property, string defaultLabel)
    {
        var e = exposes.FirstOrDefault(e => e.Property == property && !e.Consumed);
        if (e == null) return null;
        e.Consumed = true;
        var values = e.Values?.ToArray() ?? [];
        return new DiscoveredEnumFeature(e.Property!, e.Label ?? defaultLabel, e.IsControllable, values);
    }

    private static readonly string[] PositionalEndpointOrder =
    [
        "top_left", "top", "top_right",
        "left", "center_left", "center", "center_right", "right",
        "bottom_left", "bottom", "bottom_right",
        "up", "down",
    ];

    internal static bool IsGangExpose(FlatExpose e) =>
        e.Property != null &&
        e.Name == StateKey &&
        (e.Property == StateKey ||
         (GangEndpoint(e) is { Length: > 0 } ep && string.Equals(e.Property, $"state_{ep}", StringComparison.Ordinal)));

    private static string? GangEndpoint(FlatExpose e) =>
        e.Endpoint ??
        (e.Property is { } p && p.StartsWith(StatePrefix, StringComparison.Ordinal) ? p[StatePrefix.Length..] : null);

    private static bool IsStateGangProperty(string property) =>
        property == StateKey || property.StartsWith("state_l", StringComparison.Ordinal);

    private static (int Family, string Group, int Ordinal) GangOrderKey(string? endpoint)
    {
        if (string.IsNullOrEmpty(endpoint))
        {
            return (0, string.Empty, 0);
        }

        var digits = 0;
        while (digits < endpoint.Length && char.IsAsciiDigit(endpoint[^(digits + 1)]))
        {
            digits++;
        }

        if (digits > 0 &&
            int.TryParse(endpoint[^digits..], NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal))
        {
            return (1, endpoint[..^digits], ordinal);
        }

        var rank = Array.IndexOf(PositionalEndpointOrder, endpoint);
        return rank >= 0 ? (2, string.Empty, rank) : (3, endpoint, 0);
    }

    internal static List<DiscoveredSwitchChannel> ConsumeChannels(List<FlatExpose> exposes)
    {
        var gangs = exposes.Where(IsGangExpose).ToList();

        var ordered = gangs.Where(e => IsStateGangProperty(e.Property!))
                           .OrderBy(e => e.Property!, StringComparer.Ordinal)
                           .Concat(gangs.Where(e => !IsStateGangProperty(e.Property!))
                                        .Select(e => (Expose: e, Key: GangOrderKey(GangEndpoint(e))))
                                        .OrderBy(g => g.Key.Family)
                                        .ThenBy(g => g.Key.Group, StringComparer.Ordinal)
                                        .ThenBy(g => g.Key.Ordinal)
                                        .ThenBy(g => g.Expose.Property!, StringComparer.Ordinal)
                                        .Select(g => g.Expose))
                           .ToList();

        var ambiguous = ordered.GroupBy(e => e.Label ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                               .Where(g => g.Count() > 1)
                               .Select(g => g.Key)
                               .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var channels = new List<DiscoveredSwitchChannel>();
        var index = 1;

        foreach (var e in ordered)
        {
            e.Consumed = true;

            var name = e.Label;
            if (string.IsNullOrWhiteSpace(name))
            {
                name = Zigbee2MqttExposeParser.BuildDisplayName(e.Property!);
            }
            else if (ordered.Count > 1 && ambiguous.Contains(name))
            {
                name = $"{name} {index}";
            }

            var key = e.Property!;
            var sourceId = key.StartsWith(StatePrefix, StringComparison.Ordinal) ? key[StatePrefix.Length..] : key;
            channels.Add(new DiscoveredSwitchChannel(index++, name, key, e.IsControllable) { SourceId = sourceId });
        }

        return channels;
    }

    internal static DiscoveredToggleFeature? ConsumeToggle(List<FlatExpose> exposes, string property, string defaultLabel)
    {
        var e = exposes.FirstOrDefault(e => e.Property == property && !e.Consumed);
        if (e == null) return null;
        e.Consumed = true;
        return new DiscoveredToggleFeature(e.Property!, e.Label ?? defaultLabel, e.IsControllable);
    }

    internal static DiscoveredNumericFeature? ConsumeNumeric(List<FlatExpose> exposes, string property, string defaultLabel)
    {
        var e = exposes.FirstOrDefault(e => e.Property == property && !e.Consumed);
        if (e == null) return null;
        e.Consumed = true;
        return NumericFeatureOf(e, defaultLabel);
    }

    internal static DiscoveredNumericFeature? ConsumeBatteryLevel(List<FlatExpose> exposes)
    {
        if (ConsumeNumeric(exposes, "battery", "Battery Level") is { } measured) return measured;

        var e = exposes.FirstOrDefault(e => e.Property == "battery_state" && !e.Consumed);
        if (e == null) return null;
        if (e.Values != null && !e.Values.Any(Zigbee2MqttCanonicalMaps.BatteryStatePercent.ContainsKey)) return null;

        e.Consumed = true;
        return new DiscoveredNumericFeature(
            e.Property!, "Battery Level", IsControllable: false, MinValue: 0, MaxValue: 100, Step: null, Unit: "%");
    }

    internal static FlatExpose? PeekExpose(List<FlatExpose> exposes, string property) =>
        exposes.FirstOrDefault(e => e.Property == property);

    internal static DiscoveredNumericFeature NumericFeatureOf(FlatExpose e, string defaultLabel) =>
        new(e.Property!, e.Label ?? defaultLabel, e.IsControllable, e.Min, e.Max, e.Step, e.Unit);

    internal static DiscoveredNumericFeature? ConsumeBrightnessNumeric(List<FlatExpose> exposes)
    {
        var e = exposes.FirstOrDefault(e => e.Property == "brightness" && !e.Consumed);
        if (e == null) return null;
        e.Consumed = true;

        var vendorMax = (int)(e.Max ?? UnitConverters.DefaultVendorBrightnessMax);
        if (vendorMax <= 0) vendorMax = UnitConverters.DefaultVendorBrightnessMax;

        double? minPercent = e.Min is { } lo ? UnitConverters.VendorBrightnessToPercent(lo, vendorMax) : null;
        double? maxPercent = e.Max is { } ? UnitConverters.VendorBrightnessToPercent(e.Max.Value, vendorMax) : null;

        return new DiscoveredNumericFeature(
            e.Property!, e.Label ?? "Brightness", e.IsControllable, minPercent, maxPercent, Step: null, Unit: null);
    }

    internal static bool IsColorComposite(FlatExpose e) =>
        e.Type == "composite" && e.Name is "color_xy" or "color_hs";

    private static readonly HashSet<string> ColorCompositeMembers = new(StringComparer.Ordinal) { "x", "y", "hue", "saturation" };

    internal static DiscoveredColorFeature? ConsumeColor(List<FlatExpose> exposes)
    {
        var composites = exposes.Where(e => IsColorComposite(e) && !e.Consumed).ToList();
        if (composites.Count == 0) return null;

        foreach (var composite in composites)
            composite.Consumed = true;
        foreach (var member in exposes.Where(e => e.Property is { } p && ColorCompositeMembers.Contains(p)))
            member.Consumed = true;

        var colorProperty = composites[0].Property!;
        return new DiscoveredColorFeature(
            Zigbee2MqttColor.MemberKey(colorProperty, "r"), Zigbee2MqttColor.MemberKey(colorProperty, "g"), Zigbee2MqttColor.MemberKey(colorProperty, "b"),
            composites[0].Label ?? "Color", composites.Any(c => c.IsControllable));
    }

    internal static DiscoveredNumericFeature? ConsumeColorTempNumeric(List<FlatExpose> exposes)
    {
        var e = exposes.FirstOrDefault(e => e.Property == "color_temp" && !e.Consumed);
        if (e == null) return null;
        e.Consumed = true;

        double? minKelvin = e.Max is > 0 ? UnitConverters.MiredsToKelvin(e.Max.Value) : null;
        double? maxKelvin = e.Min is > 0 ? UnitConverters.MiredsToKelvin(e.Min.Value) : null;

        return new DiscoveredNumericFeature(
            e.Property!, e.Label ?? "Color Temperature", e.IsControllable, minKelvin, maxKelvin, Step: null, Unit: null);
    }

    internal static DiscoveredEnumFeature? ConsumeEffect(List<FlatExpose> exposes)
    {
        var e = exposes.FirstOrDefault(e => e.Property == "effect" && !e.Consumed);
        if (e == null || e.Values == null || e.Values.Count == 0) return null;
        e.Consumed = true;
        return new DiscoveredEnumFeature(e.Property!, e.Label ?? "Effect", e.IsControllable, e.Values.ToArray());
    }

    internal static DiscoveredEnumFeature? ConsumeEnum(
        List<FlatExpose> exposes, string property, string defaultLabel, ValueMap<string> canonicalMap)
    {
        var e = exposes.FirstOrDefault(e => e.Property == property && !e.Consumed);
        if (e == null || e.Values == null) return null;
        e.Consumed = true;

        var canonicalTokens = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var vendorValue in e.Values)
        {
            if (canonicalMap.TryMap(vendorValue, out var canonical) && seen.Add(canonical))
            {
                canonicalTokens.Add(canonical);
            }
        }

        return new DiscoveredEnumFeature(e.Property!, e.Label ?? defaultLabel, e.IsControllable, canonicalTokens);
    }

    internal static DiscoveredTextFeature? ConsumeText(List<FlatExpose> exposes, string property, string defaultLabel)
    {
        var e = exposes.FirstOrDefault(e => e.Property == property && !e.Consumed);
        if (e == null) return null;
        e.Consumed = true;
        return new DiscoveredTextFeature(e.Property!, e.Label ?? defaultLabel, e.IsControllable);
    }

    internal static List<DiscoveredUnmappedProperty> MapUnmapped(List<FlatExpose> exposes)
    {
        return exposes.Where(e => !e.Consumed && e.Property != null)
                      .Select(e => new DiscoveredUnmappedProperty(
                          e.Property!,
                          e.Label ?? e.Property!,
                          e.IsControllable,
                          e.Type ?? "text",
                          null,
                          e.Values,
                          e.Unit,
                          null))
                      .ToList();
    }
}
