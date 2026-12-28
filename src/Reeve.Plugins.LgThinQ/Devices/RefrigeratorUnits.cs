using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.LgThinQ.Devices;

internal sealed class RefrigeratorUnit : ThinQUnit
{
    private const string TargetTemperature = "targetTemperature";
    private const string WaterFilter = "waterFilterInfo";
    private const string Unit = "unit";
    private const string Fahrenheit = "F";
    private const string ChannelPath = "appliance";

    private static readonly Form InUnits = new("temperatureInUnits", "targetTemperatureC", "targetTemperatureF");
    private static readonly Form InOneUnit = new("temperature", TargetTemperature, TargetTemperature);

    private static readonly (string Location, string Label)[] KnownCompartments =
        [("FRIDGE", "Fridge"), ("FREEZER", "Freezer"), ("CONVERTIBLE", "Convertible compartment")];

    private readonly List<Compartment> compartments;

    public RefrigeratorUnit(ThinQUnitName name, JsonNode? profile)
        : base(name, ThinQExtra.Offered(
            profile,
            new ThinQExtra("refrigeration", "expressModeName", "Express mode name"),
            new ThinQExtra("refrigeration", "freshAirFilter", "Fresh air filter"),
            new ThinQExtra("refrigeration", "freshAirFilterRemainPercent", "Fresh air filter left", "%"),
            new ThinQExtra(WaterFilter, "waterFilterState", "Water filter"),
            new ThinQExtra(WaterFilter, "usedTime", "Water filter used", "months"),
            new ThinQExtra(WaterFilter, "waterFilter1RemainPercent", "Water filter 1 left", "%"),
            new ThinQExtra(WaterFilter, "waterFilter2RemainPercent", "Water filter 2 left", "%"),
            new ThinQExtra(WaterFilter, "waterFilter3RemainPercent", "Water filter 3 left", "%"),
            new ThinQExtra("ecoFriendly", "ecoFriendlyMode", "Eco-friendly mode"),
            new ThinQExtra("powerSave", "powerSaveEnabled", "Energy saving"),
            new ThinQExtra("sabbath", "sabbathMode", "Sabbath mode"))) =>
        compartments = [.. KnownCompartments.Select((known, index) =>
            Find(profile, InUnits, known.Location, known.Label, index + 1) ?? Find(profile, InOneUnit, known.Location, known.Label, index + 1)).OfType<Compartment>()];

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
            Channels = [.. compartments.Select(compartment => new ApplianceChannel(compartment.Channel, compartment.Label)
            {
                TargetTemperature = Read(compartment, state),
            })],
        };

    public override IReadOnlyList<ThinQRequest> Translate(DeviceCommand command, JsonNode state) =>
        [.. command.Values.Select(Request)];

    private static Compartment? Find(JsonNode? profile, Form form, string location, string label, int channel)
    {
        var entry = (profile as JsonObject)?[form.Resource].AtLocation(location);
        return ThinQProfile.FindIn(entry, form.Resource, form.InCelsius) is { Readable: true } property
            ? new Compartment(location, label, channel, CanonicalPropertyKey.Format(ChannelPath, channel, TargetTemperature), form, property)
            {
                IsSetInFahrenheit = form == InOneUnit && entry![Unit].Text() == Fahrenheit,
            }
            : null;
    }

    private static DiscoveredApplianceChannel Describe(Compartment compartment)
    {
        var range = compartment.Property.WriteRange ?? compartment.Property.ReadRange;
        var isFahrenheit = compartment.IsSetInFahrenheit;
        return new DiscoveredApplianceChannel(compartment.Channel, compartment.Label)
        {
            Members =
            [
                new DiscoveredChannelMember(TargetTemperature, compartment.Key, "Target temperature",
                    compartment.Property is { Writable: true, WriteRange: not null },
                    isFahrenheit ? ToCelsius(range?.Min) : range?.Min, isFahrenheit ? ToCelsius(range?.Max) : range?.Max, isFahrenheit ? null : range?.Step),
            ],
        };
    }

    private static double? Read(Compartment compartment, JsonNode state)
    {
        var (form, reading) = (compartment.Form, (state as JsonObject)?[compartment.Form.Resource].AtLocation(compartment.Location));
        var isFahrenheit = reading?[Unit].Text() is { } unit ? unit == Fahrenheit : compartment.IsSetInFahrenheit;
        return isFahrenheit && reading?[form.InFahrenheit].Number() is { } fahrenheit
            ? ToCelsius(fahrenheit)
            : reading?[form.InCelsius].Number();
    }

    private static double? ToCelsius(double? fahrenheit) =>
        fahrenheit is { } value ? Math.Round((value - 32) * 5 / 9, 1) : null;

    private ThinQRequest Request(DeviceCommandValue value)
    {
        if (compartments.Find(compartment => compartment.Key == value.Key) is not { Property: { Writable: true, WriteRange: { } range } } target
            || value.NumberValue is not { } wanted)
        {
            throw Unsupported(value);
        }

        var temperature = target.IsSetInFahrenheit
            ? Within(range, Math.Round((wanted * 9 / 5) + 32), "°F")
            : Within(range, wanted, "°C");
        var setting = new JsonObject { ["locationName"] = target.Location, [target.Form.InCelsius] = ThinQRange.Wire(temperature) };
        if (target.Form == InOneUnit)
        {
            setting[Unit] = target.IsSetInFahrenheit ? Fahrenheit : "C";
        }

        return new ThinQRequest(
            new JsonObject { [target.Form.Resource] = setting },
            new JsonObject { [target.Form.Resource] = new JsonArray(setting.DeepClone()) });
    }

    private sealed record Form(string Resource, string InCelsius, string InFahrenheit);

    private sealed record Compartment(string Location, string Label, int Channel, string Key, Form Form, ThinQProperty Property)
    {
        public bool IsSetInFahrenheit { get; init; }
    }
}

internal sealed class RefrigeratorDoorUnit(ThinQUnitName name) : ThinQUnit(name, [])
{
    private const string Door = "doorStatus";
    private const string DoorState = "doorState";
    private const string MainDoor = "MAIN";

    public static bool IsOffered(JsonNode? profile) =>
        ThinQProfile.FindIn((profile as JsonObject)?[Door].AtLocation(MainDoor), Door, DoorState) is { Readable: true };

    public override TypedDiscoveredDevice Describe(JsonNode state) =>
        new DiscoveredSensorDevice(SourceId, FriendlyName, null, ContactOpen: new DiscoveredToggleFeature("contactOpen", "Door open", false));

    public override CanonicalDevice Read(JsonNode state, ThinQEnergy? energy, DateTimeOffset now) =>
        new SensorDevice(Id, SourceId, FriendlyName, true, now,
            ContactOpen: (state as JsonObject)?[Door].AtLocation(MainDoor)?[DoorState].Text() switch
            {
                "OPEN" => true,
                "CLOSE" => false,
                _ => null,
            });

    public override IReadOnlyList<ThinQRequest> Translate(DeviceCommand command, JsonNode state) =>
        throw new NotSupportedException($"{FriendlyName} is read-only and accepts no command.");
}

internal sealed class RefrigeratorExpressUnit : ThinQUnit
{
    private const string Refrigeration = "refrigeration";
    private const string ChannelPath = "switch";

    private static readonly (string Name, string Label)[] KnownFunctions =
        [("expressMode", "Express mode"), ("rapidFreeze", "Quick freeze"), ("expressFridge", "Express cool")];

    private readonly List<Function> functions;

    public RefrigeratorExpressUnit(ThinQUnitName name, JsonNode? profile)
        : base(name, []) =>
        functions = [.. KnownFunctions.Select((known, index) => Find(profile, known.Name, known.Label, index + 1)).OfType<Function>()];

    public bool HasFunctions => functions.Count > 0;

    public override TypedDiscoveredDevice Describe(JsonNode state) =>
        new DiscoveredSwitchDevice(SourceId, FriendlyName, null,
            [.. functions.Select(function => new DiscoveredSwitchChannel(function.Channel, function.Label, function.Key, function.Property.TakesFlag))]);

    public override CanonicalDevice? Read(JsonNode state, ThinQEnergy? energy, DateTimeOffset now)
    {
        var channels = functions
            .Select(function => state.Member(Refrigeration, function.Property.Name).Flag() is { } on ? new SwitchChannel(function.Channel, on, function.Label) : null)
            .OfType<SwitchChannel>().ToList();
        return channels.Count == 0 ? null : new SwitchDevice(Id, SourceId, FriendlyName, true, now, channels);
    }

    public override IReadOnlyList<ThinQRequest> Translate(DeviceCommand command, JsonNode state) =>
        [.. command.Values.Select(Request)];

    private static Function? Find(JsonNode? profile, string name, string label, int channel) =>
        ThinQProfile.Find(profile, Refrigeration, name) is { Readable: true } property
            ? new Function(label, channel, CanonicalPropertyKey.Format(ChannelPath, channel, "isOn"), property)
            : null;

    private ThinQRequest Request(DeviceCommandValue value) =>
        functions.Find(function => function.Key == value.Key) is { Property.TakesFlag: true } target && value.BoolValue is { } on
            ? ThinQRequest.Setting(target.Property.Payload(on))
            : throw Unsupported(value);

    private sealed record Function(string Label, int Channel, string Key, ThinQProperty Property);
}
