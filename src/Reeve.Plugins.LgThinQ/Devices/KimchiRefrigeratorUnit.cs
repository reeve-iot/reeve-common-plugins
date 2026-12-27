using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.LgThinQ.Devices;

internal sealed class KimchiRefrigeratorUnit : ThinQUnit
{
    private const string Temperature = "temperature";
    private const string TargetTemperature = "targetTemperature";
    private const string TemperatureLevel = "temperatureLevel";
    private const string NumericMarker = "TEMPERATURE_NUMBER";
    private const string ChannelPath = "appliance";

    private static readonly Dictionary<string, (int Channel, string Label)> Compartments = new(StringComparer.Ordinal)
    {
        ["TOP"] = (1, "Top"),
        ["MIDDLE"] = (2, "Middle"),
        ["BOTTOM"] = (3, "Bottom"),
        ["LEFT"] = (4, "Left"),
        ["RIGHT"] = (5, "Right"),
        ["SINGLE"] = (6, "Compartment"),
    };

    private readonly List<Compartment> compartments;

    public KimchiRefrigeratorUnit(ThinQUnitName name, JsonNode? profile)
        : base(name, ThinQExtra.Offered(
            profile,
            new ThinQExtra("refrigeration", "oneTouchFilter", "One-touch filter"),
            new ThinQExtra("refrigeration", "freshAirFilter", "Fresh air filter"))) =>
        compartments = [.. (((profile as JsonObject)?[Temperature] as JsonArray)?.OfType<JsonObject>() ?? []).Select(ReadCompartment).OfType<Compartment>()];

    public bool HasCompartments => compartments.Count > 0;

    public override TypedDiscoveredDevice Describe(JsonNode state) =>
        new DiscoveredApplianceDevice(SourceId, FriendlyName, null,
            DeviceClass: new DiscoveredEnumFeature("deviceClass", "Device class", false, [ApplianceDeviceClassTokens.Refrigerator]),
            UnmappedProperties: DescribeExtras())
        {
            Channels = [.. compartments.Select(Describe)],
        };

    public override CanonicalDevice Read(JsonNode state, ThinQEnergy? energy, DateTimeOffset now) =>
        new ApplianceDevice(Id, SourceId, FriendlyName, true, now,
            DeviceClass: ApplianceDeviceClassTokens.Refrigerator,
            UnmappedProperties: ReadExtras(state, energy))
        {
            Channels = [.. compartments.Select(compartment => Read(compartment, state))],
        };

    public override IReadOnlyList<ThinQRequest> Translate(DeviceCommand command, JsonNode state) =>
        throw new NotSupportedException($"{FriendlyName} is read-only and accepts no command.");

    private static Compartment? ReadCompartment(JsonObject entry)
    {
        if (ThinQProfile.FindIn(entry, Temperature, TargetTemperature) is not { Readable: true } property
            || ThinQJson.LocationOf(entry) is not { } location || !Compartments.TryGetValue(location, out var known))
        {
            return null;
        }

        var levels = property.ReadValues.Where(value => value != NumericMarker).ToList();
        return new Compartment(location, known.Channel, known.Label, levels.Count == 0 || levels.Count < property.ReadValues.Count, levels);
    }

    private static DiscoveredApplianceChannel Describe(Compartment compartment)
    {
        var members = new List<DiscoveredChannelMember>();
        if (compartment.HasNumber)
        {
            members.Add(new DiscoveredChannelMember(TargetTemperature, Key(compartment, TargetTemperature), "Target temperature", false));
        }

        if (compartment.Levels.Count > 0)
        {
            members.Add(new DiscoveredChannelMember(TemperatureLevel, Key(compartment, TemperatureLevel), "Temperature level", false,
                AllowedValues: [.. compartment.Levels.Select(ThinQMaps.Open)]));
        }

        return new DiscoveredApplianceChannel(compartment.Channel, compartment.Label) { Members = members };
    }

    private static ApplianceChannel Read(Compartment compartment, JsonNode state)
    {
        var value = (state as JsonObject)?[Temperature].AtLocation(compartment.Location)?[TargetTemperature];
        return new ApplianceChannel(compartment.Channel, compartment.Label)
        {
            TargetTemperature = compartment.HasNumber ? value.Number() : null,
            TemperatureLevel = compartment.Levels.Count > 0 && value.Text() is { } level ? ThinQMaps.Open(level) : null,
        };
    }

    private static string Key(Compartment compartment, string member) =>
        CanonicalPropertyKey.Format(ChannelPath, compartment.Channel, member);

    private sealed record Compartment(string Location, int Channel, string Label, bool HasNumber, IReadOnlyList<string> Levels);
}
