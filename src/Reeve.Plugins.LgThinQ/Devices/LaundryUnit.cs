using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.LgThinQ.Devices;

internal sealed record LaundryKind(string DeviceClass, string OperationName)
{
    public static readonly LaundryKind Washer = new(ApplianceDeviceClassTokens.LaundryWasher, "washerOperationMode");
    public static readonly LaundryKind Dryer = new(ApplianceDeviceClassTokens.LaundryDryer, "dryerOperationMode");
}

internal sealed class LaundryUnit(ThinQUnitName name, LaundryKind kind, JsonNode? profile, string? location, bool reportsErrors)
    : ThinQUnit(name, ThinQExtra.Offered(
        profile,
        new ThinQExtra("remoteControlEnable", "remoteControlEnabled", "Remote control enabled"),
        new ThinQExtra("cycle", "cycleCount", "Cycles", "cycles")))
{
    private const string Off = ThinQMaps.PowerOff;

    private static readonly Dictionary<string, string> CommandWires = new(StringComparer.Ordinal)
    {
        [ApplianceCommandTokens.Start] = ThinQMaps.Start,
        [ApplianceCommandTokens.Stop] = ThinQMaps.Stop,
    };

    private readonly ThinQProperty? operation = ThinQProfile.Find(profile, "operation", kind.OperationName);
    private readonly ThinQProperty? remaining = ThinQProfile.Find(profile, "timer", "remainMinute");

    public override TypedDiscoveredDevice Describe(JsonNode state)
    {
        var commands = CommandWires.Where(entry => operation?.WriteValues.Contains(entry.Value) == true).Select(entry => entry.Key).ToList();
        return new DiscoveredApplianceDevice(SourceId, FriendlyName, null,
            DeviceClass: new DiscoveredEnumFeature("deviceClass", "Device class", false, [kind.DeviceClass]),
            OperationalState: new DiscoveredEnumFeature("operationalState", "State", false, ApplianceOperationalStateTokens.All),
            Command: commands.Count > 0 ? new DiscoveredEnumFeature("command", "Command", true, commands) : null,
            Phase: new DiscoveredTextFeature("phase", "Phase", false),
            RemainingTime: remaining is null ? null : new DiscoveredNumericFeature("remainingTime", "Remaining time", false, Unit: "s"),
            Error: reportsErrors ? new DiscoveredTextFeature("error", "Error", false) : null,
            IsOn: new DiscoveredToggleFeature("isOn", "Power", CanSwitch(operation)),
            UnmappedProperties: DescribeExtras());
    }

    public override CanonicalDevice Read(JsonNode state, ThinQEnergy? energy, DateTimeOffset now)
    {
        var part = Part(state);
        var phase = part.Member("runState", "currentState").Text();
        return new ApplianceDevice(Id, SourceId, FriendlyName, true, now,
            DeviceClass: kind.DeviceClass,
            OperationalState: ThinQMaps.OperationalState(phase),
            Phase: phase is null ? null : ThinQMaps.Open(phase),
            RemainingTime: phase is null or Off ? null : RemainingSeconds(part),
            Error: reportsErrors && (part?["error"] ?? (state as JsonObject)?["error"]).Text() is { } error ? ThinQMaps.Open(error) : null,
            IsOn: phase is null ? null : phase != Off,
            UnmappedProperties: ReadExtras(part, energy));
    }

    public override IReadOnlyList<ThinQRequest> Translate(DeviceCommand command, JsonNode state) =>
        [.. command.Values.OrderBy(value => value.Key != "appliance.isOn").Select(Request)];

    private ThinQRequest Request(DeviceCommandValue value) => value.Key switch
    {
        "appliance.isOn" when CanSwitch(operation) && value.BoolValue is { } on =>
            Power(operation!, on) with { Payload = Payload(on ? ThinQMaps.PowerOn : ThinQMaps.PowerOff), Requested = null },
        "appliance.command" when value.TokenValue is { } token && CommandWires.TryGetValue(token, out var wire)
            && operation?.WriteValues.Contains(wire) == true => new ThinQRequest(Payload(wire)),
        _ => throw Unsupported(value),
    };

    private JsonObject Payload(string wire)
    {
        var payload = operation!.Payload(wire);
        if (location is not null)
        {
            payload["location"] = new JsonObject { ["locationName"] = location };
        }

        return payload;
    }

    private JsonObject? Part(JsonNode state) => location is null ? state as JsonObject : state.AtLocation(location);

    private static int? RemainingSeconds(JsonObject? part)
    {
        var minutes = ((part.Member("timer", "remainHour").Number() ?? 0) * 60) + (part.Member("timer", "remainMinute").Number() ?? 0);
        return minutes > 0 ? (int)(minutes * 60) : null;
    }
}
