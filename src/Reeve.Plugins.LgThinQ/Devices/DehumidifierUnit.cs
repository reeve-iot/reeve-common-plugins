using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.LgThinQ.Devices;

internal sealed class DehumidifierUnit(ThinQUnitName name, JsonNode? profile)
    : ThinQUnit(name, ThinQExtra.Offered(
        profile,
        new ThinQExtra("airFlow", "windStrengthLevel", "Wind strength"),
        new ThinQExtra("airFlow", "windStrength", "Wind strength")))
{
    private const string Humidity = "humidity";

    private readonly ThinQProperty? power = ThinQProfile.Find(profile, "operation", "dehumidifierOperationMode");
    private readonly ThinQProperty? jobMode = ThinQProfile.Find(profile, "dehumidifierJobMode", "currentJobMode");
    private readonly ThinQProperty? current = ThinQProfile.Find(profile, Humidity, "currentHumidity");
    private readonly ThinQProperty? target = ThinQProfile.Find(profile, Humidity, "targetHumidity");

    public override TypedDiscoveredDevice Describe(JsonNode state)
    {
        var range = target?.WriteRange;
        return new DiscoveredHumidifierDevice(SourceId, FriendlyName, null,
            IsOn: new DiscoveredToggleFeature("isOn", "Power", CanSwitch(power)),
            CurrentHumidity: Reading(current, "Humidity", "%"),
            TargetHumidity: target is null
                ? null
                : new DiscoveredNumericFeature("targetHumidity", "Target humidity", range is not null, range?.Min, range?.Max, range?.Step, "%"),
            Mode: OpenModes.Describe(jobMode, "mode"),
            DeviceClass: new DiscoveredEnumFeature("deviceClass", "Device class", false, [HumidifierDeviceClassTokens.Dehumidifier]),
            UnmappedProperties: DescribeExtras());
    }

    public override CanonicalDevice? Read(JsonNode state, ThinQEnergy? energy, DateTimeOffset now) =>
        IsOn(state.Member("operation", "dehumidifierOperationMode").Text()) is not { } on ? null : new HumidifierDevice(Id, SourceId, FriendlyName, true, now,
            IsOn: on,
            CurrentHumidity: state.Member(Humidity, "currentHumidity").Number(),
            TargetHumidity: state.Member(Humidity, "targetHumidity").Number() is { } percent ? (int)Math.Round(percent) : null,
            Mode: OpenModes.Read(jobMode, state),
            DeviceClass: HumidifierDeviceClassTokens.Dehumidifier,
            UnmappedProperties: ReadExtras(state, energy));

    public override IReadOnlyList<ThinQRequest> Translate(DeviceCommand command, JsonNode state) =>
        [.. command.Values.OrderBy(value => value.Key != "humidifier.isOn").Select(Request)];

    private ThinQRequest Request(DeviceCommandValue value) => value.Key switch
    {
        "humidifier.isOn" when CanSwitch(power) && value.BoolValue is { } on => Power(power!, on),
        "humidifier.targetHumidity" when target is { Writable: true, WriteRange: { } range } && value.NumberValue is { } percent =>
            ThinQRequest.Setting(target.Payload(ThinQRange.Wire(Within(range, percent, "%")))),
        "humidifier.mode" when OpenModes.Command(jobMode, value) is { } wire => ThinQRequest.Setting(jobMode!.Payload(wire)),
        _ => throw Unsupported(value),
    };
}
