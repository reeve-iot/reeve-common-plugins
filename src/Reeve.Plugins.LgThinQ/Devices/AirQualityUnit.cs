using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.LgThinQ.Devices;

internal sealed class AirQualityUnit(ThinQUnitName name, JsonNode? profile)
    : ThinQUnit(name, ThinQExtra.Offered(
        profile,
        new ThinQExtra(AirReadings.Resource, AirReadings.Level, "Overall air quality"),
        new ThinQExtra(AirReadings.Resource, "monitoringEnabled", "Air quality monitoring")))
{
    private readonly ThinQProperty? pm1 = AirReadings.Find(profile, AirReadings.Pm1);
    private readonly ThinQProperty? pm25 = AirReadings.Find(profile, AirReadings.Pm25);
    private readonly ThinQProperty? pm10 = AirReadings.Find(profile, AirReadings.Pm10);

    public static bool IsOffered(JsonNode? profile) =>
        new[] { AirReadings.Pm1, AirReadings.Pm25, AirReadings.Pm10 }.Any(name => AirReadings.Find(profile, name) is not null);

    public override TypedDiscoveredDevice Describe(JsonNode state) =>
        new DiscoveredSensorDevice(SourceId, FriendlyName, null,
            Pm1: Reading(pm1, "PM1", AirReadings.Density),
            Pm25: Reading(pm25, "PM2.5", AirReadings.Density),
            Pm10: Reading(pm10, "PM10", AirReadings.Density),
            UnmappedProperties: DescribeExtras());

    public override CanonicalDevice Read(JsonNode state, ThinQEnergy? energy, DateTimeOffset now) =>
        new SensorDevice(Id, SourceId, FriendlyName, true, now,
            Pm1: AirReadings.Value(pm1, state),
            Pm25: AirReadings.Value(pm25, state),
            Pm10: AirReadings.Value(pm10, state),
            UnmappedProperties: ReadExtras(state, energy));

    public override IReadOnlyList<ThinQRequest> Translate(DeviceCommand command, JsonNode state) =>
        throw new NotSupportedException($"{FriendlyName} is read-only and accepts no command.");
}

internal static class AirReadings
{
    public const string Resource = "airQualitySensor";
    public const string Pm1 = "PM1";
    public const string Pm25 = "PM2";
    public const string Pm10 = "PM10";
    public const string Humidity = "humidity";
    public const string Level = "totalPollutionLevel";
    public const string Density = "µg/m³";

    public static ThinQProperty? Find(JsonNode? profile, string name) =>
        ThinQProfile.Find(profile, Resource, name) is { Readable: true } property ? property : null;

    public static double? Value(ThinQProperty? property, JsonNode state) =>
        property is null ? null : state.Member(Resource, property.Name).Number();
}
