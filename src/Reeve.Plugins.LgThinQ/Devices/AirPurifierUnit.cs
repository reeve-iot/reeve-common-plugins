using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.LgThinQ.Devices;

internal sealed class AirPurifierUnit(ThinQUnitName name, JsonNode? profile)
    : ThinQUnit(name, ThinQExtra.Offered(
        profile,
        new ThinQExtra(AirFlow, "windStrength", "Wind strength"),
        new ThinQExtra("filterInfo", "filterRemainPercent", "Filter remaining", "%"),
        new ThinQExtra("filterInfo", "topFilterRemainPercent", "Top filter remaining", "%")))
{
    private const string AirFlow = "airFlow";

    private static readonly string[] Qualities =
        [AirQualityTokens.Good, AirQualityTokens.Moderate, AirQualityTokens.Poor, AirQualityTokens.VeryPoor];

    private readonly ThinQProperty? power = ThinQProfile.Find(profile, "operation", "airPurifierOperationMode");
    private readonly ThinQProperty? jobMode = ThinQProfile.Find(profile, "airPurifierJobMode", "currentJobMode");
    private readonly ThinQProperty? wind = ThinQProfile.Find(profile, AirFlow, "windStrength");
    private readonly ThinQProperty? humidity = AirReadings.Find(profile, AirReadings.Humidity);
    private readonly ThinQProperty? pm1 = AirReadings.Find(profile, AirReadings.Pm1);
    private readonly ThinQProperty? pm25 = AirReadings.Find(profile, AirReadings.Pm25);
    private readonly ThinQProperty? pm10 = AirReadings.Find(profile, AirReadings.Pm10);
    private readonly ThinQProperty? level = AirReadings.Find(profile, AirReadings.Level);

    public override TypedDiscoveredDevice Describe(JsonNode state) =>
        new DiscoveredAirPurifierDevice(SourceId, FriendlyName, null,
            State: new DiscoveredToggleFeature("isOn", "Power", CanSwitch(power)),
            FanMode: FanModes() is { Count: > 0 } modes ? new DiscoveredEnumFeature("fanMode", "Fan mode", wind!.Writable, modes) : null,
            PresetMode: OpenModes.Describe(jobMode, "presetMode"),
            Humidity: Reading(humidity, "Humidity", "%"),
            Pm1: Reading(pm1, "PM1", AirReadings.Density),
            Pm25: Reading(pm25, "PM2.5", AirReadings.Density),
            Pm10: Reading(pm10, "PM10", AirReadings.Density),
            AirQuality: level is null ? null : new DiscoveredEnumFeature("airQuality", "Air quality", false, Qualities),
            UnmappedProperties: DescribeExtras());

    public override CanonicalDevice? Read(JsonNode state, ThinQEnergy? energy, DateTimeOffset now) =>
        IsOn(state.Member("operation", "airPurifierOperationMode").Text()) is not { } on ? null : new AirPurifierDevice(Id, SourceId, FriendlyName, true, now,
            IsOn: on,
            FanMode: wind is null ? null : ThinQMaps.PurifierFanMode(state.Member(wind.Resource, wind.Name).Text()),
            PresetMode: OpenModes.Read(jobMode, state),
            Humidity: AirReadings.Value(humidity, state),
            Pm1: AirReadings.Value(pm1, state),
            Pm25: AirReadings.Value(pm25, state),
            Pm10: AirReadings.Value(pm10, state),
            AirQuality: level is null ? null : ThinQMaps.AirQuality(state.Member(level.Resource, level.Name).Text()),
            UnmappedProperties: ReadExtras(state, energy));

    public override IReadOnlyList<ThinQRequest> Translate(DeviceCommand command, JsonNode state) =>
        [.. command.Values.OrderBy(value => value.Key != "airpurifier.isOn").Select(Request)];

    private ThinQRequest Request(DeviceCommandValue value) => value.Key switch
    {
        "airpurifier.isOn" when CanSwitch(power) && value.BoolValue is { } on => Power(power!, on),
        "airpurifier.fanMode" when wind is { Writable: true } && value.TokenValue is { } token
            && ThinQMaps.PurifierFanModeCommand(token, wind.WriteValues) is { } wire => ThinQRequest.Setting(wind.Payload(wire)),
        "airpurifier.presetMode" when OpenModes.Command(jobMode, value) is { } wire => ThinQRequest.Setting(jobMode!.Payload(wire)),
        _ => throw Unsupported(value),
    };

    private List<string> FanModes() =>
        [.. (wind is { Writable: true } ? wind.WriteValues : wind?.ReadValues ?? []).Select(ThinQMaps.PurifierFanMode).OfType<string>().Distinct()];
}

internal static class OpenModes
{
    public static DiscoveredEnumFeature? Describe(ThinQProperty? property, string key) =>
        Offered(property) is { Count: > 0 } values
            ? new DiscoveredEnumFeature(key, "Mode", property!.Writable, [.. values.Select(ThinQMaps.Open)])
            : null;

    public static string? Read(ThinQProperty? property, JsonNode state) =>
        property is null || state.Member(property.Resource, property.Name).Text() is not { } wire ? null : ThinQMaps.Open(wire);

    public static string? Command(ThinQProperty? property, DeviceCommandValue value) =>
        property is { Writable: true }
            ? property.WriteValues.FirstOrDefault(wire => ThinQMaps.Open(wire) == (value.TokenValue ?? value.TextValue))
            : null;

    private static IReadOnlyList<string> Offered(ThinQProperty? property) =>
        property is null ? [] : property.Writable ? property.WriteValues : property.ReadValues;
}
