using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.LgThinQ.Devices;

internal sealed class AirConditionerUnit : ThinQUnit
{
    private const string ModeKey = "climate.mode";
    private const string TargetKey = "climate.targetTemperature";
    private const string FanModeKey = "climate.fanMode";
    private const string SwingKey = "climate.swingMode";
    private const string SwingHorizontalKey = "climate.swingHorizontalMode";

    private const string Temperatures = "temperatureInUnits";
    private const string TargetTemperature = "targetTemperature";
    private const string Celsius = "C";
    private const string Direction = "windDirection";
    private const string AirFlow = "airFlow";

    private static readonly string[] SetpointModes = [ThinQMaps.Cool, ThinQMaps.Heat, ThinQMaps.Auto];
    private static readonly string[] SwingTokens = [ClimateSwingModeTokens.Off, ClimateSwingModeTokens.On];

    private readonly ThinQProperty? power;
    private readonly ThinQProperty? jobMode;
    private readonly ThinQProperty? wind;
    private readonly ThinQProperty? swing;
    private readonly ThinQProperty? swingHorizontal;
    private readonly ThinQProperty? humidity;
    private readonly ThinQProperty? currentTemperature;
    private readonly ThinQProperty? targetTemperature;
    private readonly Dictionary<string, ThinQProperty> setpoints;

    public AirConditionerUnit(ThinQUnitName name, JsonNode? profile)
        : base(name, ThinQExtra.Offered(
            profile,
            new ThinQExtra("airConJobMode", "currentJobMode", "Job mode"),
            new ThinQExtra(AirFlow, "windStrengthDetail", "Wind strength"),
            new ThinQExtra("powerSave", "powerSaveEnabled", "Energy saving"),
            new ThinQExtra("filterInfo", "filterLifetime", "Filter remaining", "h"),
            new ThinQExtra("filterInfo", "usedTime", "Filter used", "h"),
            new ThinQExtra("filterInfo", "filterRemainPercent", "Filter remaining", "%")))
    {
        power = ThinQProfile.Find(profile, "operation", "airConOperationMode");
        jobMode = ThinQProfile.Find(profile, "airConJobMode", "currentJobMode");
        wind = ThinQProfile.Find(profile, AirFlow, "windStrength") ?? ThinQProfile.Find(profile, AirFlow, "windStrengthDetail");
        swing = ThinQProfile.Find(profile, Direction, "rotateUpDown");
        swingHorizontal = ThinQProfile.Find(profile, Direction, "rotateLeftRight");
        humidity = ThinQProfile.Find(profile, "airQualitySensor", "humidity");

        var celsius = (profile as JsonObject)?[Temperatures].InUnit(Celsius);
        currentTemperature = ThinQProfile.FindIn(celsius, Temperatures, "currentTemperature");
        targetTemperature = ThinQProfile.FindIn(celsius, Temperatures, TargetTemperature);
        setpoints = SetpointModes
            .Select(mode => (mode, property: ThinQProfile.FindIn(celsius, Temperatures, $"{mode.ToLowerInvariant()}TargetTemperature")))
            .Where(entry => entry.property is { Writable: true, WriteRange: not null })
            .ToDictionary(entry => entry.mode, entry => entry.property!, StringComparer.Ordinal);
    }

    public override string Domain(JsonNode state) => Range(state)?.ToString() ?? string.Empty;

    public override TypedDiscoveredDevice Describe(JsonNode state)
    {
        var range = Range(state);
        return new DiscoveredClimateDevice(SourceId, FriendlyName, null,
            CurrentTemperature: Reading(currentTemperature, "Current temperature", "°C"),
            TargetTemperature: targetTemperature is null
                ? null
                : new DiscoveredNumericFeature(TargetTemperature, "Target temperature", range is not null, range?.Min, range?.Max, range?.Step, "°C"),
            Mode: Modes() is { Count: > 0 } modes ? new DiscoveredEnumFeature("mode", "Mode", jobMode is { Writable: true } || CanSwitch(power), modes) : null,
            CurrentHumidity: Reading(humidity, "Humidity", "%"),
            FanMode: FanModes() is { Count: > 0 } fans ? new DiscoveredEnumFeature("fanMode", "Fan mode", wind!.Writable, fans) : null,
            SwingMode: Swing(swing, "Swing"),
            SwingHorizontalMode: Swing(swingHorizontal, "Horizontal swing"),
            UnmappedProperties: DescribeExtras());
    }

    public override CanonicalDevice Read(JsonNode state, ThinQEnergy? energy, DateTimeOffset now)
    {
        var celsius = (state as JsonObject)?[Temperatures].InUnit(Celsius);
        var mode = Mode(state);
        return new ClimateDevice(Id, SourceId, FriendlyName, true, now,
            CurrentTemperature: celsius?["currentTemperature"].Number(),
            TargetTemperature: HoldsTemperature(state) ? celsius?[TargetTemperature].Number() : null,
            Mode: mode,
            CurrentHumidity: humidity is null ? null : state.Member(humidity.Resource, humidity.Name).Number(),
            FanMode: wind is null ? null : ThinQMaps.ClimateFanMode(state.Member(wind.Resource, wind.Name).Text()),
            SwingMode: SwingToken(swing, state),
            SwingHorizontalMode: SwingToken(swingHorizontal, state),
            UnmappedProperties: ReadExtras(state, energy));
    }

    public override IReadOnlyList<ThinQRequest> Translate(DeviceCommand command, JsonNode state)
    {
        var mode = command.Values.FirstOrDefault(value => value.Key == ModeKey);
        var requests = new List<ThinQRequest>(mode is null ? [] : ModeRequests(mode, state));
        var target = mode?.TokenValue is { } token ? ThinQMaps.ClimateModeCommand(token) : JobMode(state);
        requests.AddRange(command.Values.Where(value => value.Key != ModeKey).Select(value => Setting(value, target, state)));
        return requests;
    }

    private IEnumerable<ThinQRequest> ModeRequests(DeviceCommandValue value, JsonNode state)
    {
        if (value.TokenValue == ClimateModeTokens.SystemOff && CanSwitch(power))
        {
            return [Power(power!, on: false)];
        }

        if (value.TokenValue is not { } token || ThinQMaps.ClimateModeCommand(token) is not { } wire
            || jobMode is not { Writable: true } || !jobMode.WriteValues.Contains(wire))
        {
            throw Unsupported(value);
        }

        var change = ThinQRequest.Setting(jobMode.Payload(wire));
        return CanSwitch(power) && PowerState(state) != true ? [Power(power!, on: true), change] : [change];
    }

    private ThinQRequest Setting(DeviceCommandValue value, string? mode, JsonNode state) => value.Key switch
    {
        TargetKey when value.NumberValue is { } celsius => Temperature(celsius, mode, state),
        FanModeKey when wind is { Writable: true } && value.TokenValue is { } token
            && ThinQMaps.ClimateFanModeCommand(token, wind.WriteValues) is { } wire => ThinQRequest.Setting(wind.Payload(wire)),
        SwingKey when swing is { TakesFlag: true } && SwingFlag(value) is { } on => ThinQRequest.Setting(swing.Payload(on)),
        SwingHorizontalKey when swingHorizontal is { TakesFlag: true } && SwingFlag(value) is { } on =>
            ThinQRequest.Setting(swingHorizontal.Payload(on)),
        _ => throw Unsupported(value),
    };

    private ThinQRequest Temperature(double celsius, string? mode, JsonNode state)
    {
        if (HoldsTwoSetpoints(state))
        {
            throw new NotSupportedException(
                $"{FriendlyName} keeps separate heating and cooling temperatures, which this plugin does not set. The command was not sent.");
        }

        if (mode == ThinQMaps.EnergySaving)
        {
            mode = ThinQMaps.Cool;
        }

        if (mode is null || !setpoints.TryGetValue(mode, out var property))
        {
            throw new NotSupportedException($"{FriendlyName} takes no target temperature in its present mode. The command was not sent.");
        }

        var value = Within(property.WriteRange!, celsius, "°C");
        return new ThinQRequest(
            new JsonObject { [Temperatures] = new JsonObject { [property.Name] = ThinQRange.Wire(value), ["unit"] = Celsius } },
            new JsonObject
            {
                [Temperatures] = new JsonArray(new JsonObject { ["unit"] = Celsius, [TargetTemperature] = ThinQRange.Wire(value) }),
            });
    }

    private ThinQRange? Range(JsonNode state)
    {
        if (HoldsTwoSetpoints(state))
        {
            return null;
        }

        var preferred = JobMode(state) is { } mode && setpoints.TryGetValue(mode, out var own) ? own : null;
        return (preferred ?? SetpointModes.Select(setpoints.GetValueOrDefault).FirstOrDefault(property => property is not null))?.WriteRange;
    }

    private bool HoldsTemperature(JsonNode state) =>
        PowerState(state) == true && !HoldsTwoSetpoints(state)
        && JobMode(state) is ThinQMaps.Cool or ThinQMaps.Heat or ThinQMaps.Auto or ThinQMaps.EnergySaving;

    private static bool HoldsTwoSetpoints(JsonNode state) => state.Member("twoSetTemperature", "twoSetEnabled").Flag() == true;

    private string? Mode(JsonNode state) => PowerState(state) switch
    {
        true => ThinQMaps.ClimateMode(JobMode(state)),
        false => ClimateModeTokens.SystemOff,
        null => null,
    };

    private bool? PowerState(JsonNode state) => power is null ? null : IsOn(state.Member(power.Resource, power.Name).Text());

    private string? JobMode(JsonNode state) => jobMode is null ? null : state.Member(jobMode.Resource, jobMode.Name).Text();

    private List<string> Modes()
    {
        var offered = jobMode is { Writable: true } ? jobMode.WriteValues : jobMode?.ReadValues ?? [];
        var modes = ThinQMaps.OfferedClimateModes(offered).ToList();
        if (power is not null)
        {
            modes.Insert(0, ClimateModeTokens.SystemOff);
        }

        return modes;
    }

    private List<string> FanModes() =>
        [.. (wind is { Writable: true } ? wind.WriteValues : wind?.ReadValues ?? []).Select(ThinQMaps.ClimateFanMode).OfType<string>().Distinct()];

    private static DiscoveredEnumFeature? Swing(ThinQProperty? property, string label) =>
        property is { Readable: true } ? new DiscoveredEnumFeature(property.Name, label, property.TakesFlag, SwingTokens) : null;

    private static string? SwingToken(ThinQProperty? property, JsonNode state) =>
        property is null
            ? null
            : state.Member(property.Resource, property.Name).Flag() switch
            {
                true => ClimateSwingModeTokens.On,
                false => ClimateSwingModeTokens.Off,
                null => null,
            };

    private static bool? SwingFlag(DeviceCommandValue value) => value.TokenValue switch
    {
        ClimateSwingModeTokens.On => true,
        ClimateSwingModeTokens.Off => false,
        _ => null,
    };
}
