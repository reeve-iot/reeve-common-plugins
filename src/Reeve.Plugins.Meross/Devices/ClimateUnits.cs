using System.Globalization;
using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Meross.Protocol;

namespace Reeve.Plugins.Meross.Devices;

internal sealed record ClimateDirection(string Mode, string Running)
{
    public static readonly ClimateDirection Heating = new(ClimateModeTokens.Heat, ClimateRunningStateTokens.Heat);
    public static readonly ClimateDirection Cooling = new(ClimateModeTokens.Cool, ClimateRunningStateTokens.Cool);
}

internal static class ClimateKeys
{
    public const string Mode = "climate.mode";
    public const string TargetTemperature = "climate.targetTemperature";
    public const string Preset = "climate.preset";
    public const double Step = 0.5;

    public static DiscoveredClimateDevice Describe(
        string sourceId, string friendlyName, double? min, double? max, IReadOnlyCollection<string> presets, bool battery,
        ClimateDirection direction) =>
        new(sourceId, friendlyName, null,
            CurrentTemperature: new DiscoveredNumericFeature("currentTemperature", "Current Temperature", false, Unit: "°C"),
            TargetTemperature: new DiscoveredNumericFeature("targetTemperature", "Target Temperature", true, min, max, Step, "°C"),
            Mode: new DiscoveredEnumFeature("mode", "Mode", true, [ClimateModeTokens.SystemOff, direction.Mode]),
            RunningState: new DiscoveredEnumFeature("runningState", "Running State", false,
                [ClimateRunningStateTokens.Idle, direction.Running]),
            Preset: new DiscoveredEnumFeature("preset", "Preset", true, presets),
            BatteryLevel: battery ? new DiscoveredNumericFeature("battery", "Battery", false, 0, 100, 1, "%") : null);

    public static bool? ModeCommand(DeviceCommandValue value, ClimateDirection direction) =>
        value.TokenValue == direction.Mode ? true
        : value.TokenValue == ClimateModeTokens.SystemOff ? false
        : null;

    public static string? RunningState(bool on, bool? active, ClimateDirection direction) => (on, active) switch
    {
        (false, _) or (true, false) => ClimateRunningStateTokens.Idle,
        (true, true) => direction.Running,
        _ => null,
    };

    public static int SetpointCommand(string friendlyName, double celsius, double? min, double? max)
    {
        if (min is null || max is null)
        {
            throw new InvalidOperationException(
                $"The temperature range of {friendlyName} is not known yet, so the target temperature was not sent.");
        }

        if (!double.IsFinite(celsius) || celsius < min || celsius > max)
        {
            throw new NotSupportedException(
                string.Create(CultureInfo.InvariantCulture, $"{friendlyName} accepts a target temperature from {min} to {max} °C."));
        }

        return MerossCanonicalMaps.TemperatureCommand(celsius);
    }
}

internal sealed class ThermostatUnit(string sourceId, string friendlyName, int channel, double? min, double? max, ClimateDirection direction)
    : MerossUnit(sourceId, friendlyName)
{
    public override string Signature => $"thermostat:{channel}:{min}:{max}:{direction.Mode}";

    public override TypedDiscoveredDevice Describe() =>
        ClimateKeys.Describe(SourceId, FriendlyName, min, max, MerossCanonicalMaps.ThermostatPresetTokens, battery: false, direction);

    public override CanonicalDevice? Read(MerossSnapshot snapshot, DateTimeOffset observedAt)
    {
        var mode = MerossJson.ByChannel(snapshot.Digest.Child(MerossKeys.Thermostat)?[MerossKeys.Mode], channel);
        if (mode.Integer(MerossKeys.OnOff) is not { } onoff)
        {
            return null;
        }

        return new ClimateDevice(Id, SourceId, FriendlyName, true, observedAt,
            CurrentTemperature: MerossCanonicalMaps.Temperature(mode.Number("currentTemp")),
            TargetTemperature: MerossCanonicalMaps.Temperature(mode.Number("targetTemp")),
            SetpointMin: MerossCanonicalMaps.Temperature(mode.Number(MerossKeys.Min)),
            SetpointMax: MerossCanonicalMaps.Temperature(mode.Number(MerossKeys.Max)),
            Mode: onoff != 0 ? direction.Mode : ClimateModeTokens.SystemOff,
            RunningState: ClimateKeys.RunningState(onoff != 0, mode.Integer(MerossKeys.State) is { } state ? state != 0 : null, direction),
            Preset: MerossCanonicalMaps.ThermostatPreset(mode.Integer(MerossKeys.Mode)));
    }

    public override IReadOnlyList<MerossRequest> Translate(DeviceCommand command, MerossSnapshot snapshot)
    {
        var change = new JsonObject { [MerossKeys.Channel] = channel };
        foreach (var value in command.Values)
        {
            switch (value.Key)
            {
                case ClimateKeys.Mode when ClimateKeys.ModeCommand(value, direction) is { } on:
                    change[MerossKeys.OnOff] = on ? 1 : 0;
                    break;
                case ClimateKeys.TargetTemperature when value.NumberValue is { } celsius:
                    change[MerossKeys.Mode] = MerossCanonicalMaps.ThermostatManualMode;
                    change["manualTemp"] = ClimateKeys.SetpointCommand(FriendlyName, celsius, min, max);
                    break;
                case ClimateKeys.Preset when value.TokenValue is { } token && MerossCanonicalMaps.ThermostatPresetCommand(token) is { } mode:
                    change[MerossKeys.Mode] = mode;
                    change[MerossKeys.OnOff] = 1;
                    break;
                default:
                    throw Unsupported(value);
            }
        }

        return change.Count == 1
            ? []
            : [new MerossRequest(MerossNamespaces.ThermostatMode, MerossMethods.Set, new JsonObject { [MerossKeys.Mode] = new JsonArray(change) })];
    }
}

internal sealed class HubValveUnit(string sourceId, string friendlyName, string subdeviceId, string kind)
    : HubSubdeviceUnit(sourceId, friendlyName, subdeviceId)
{
    public override string Signature => $"valve:{SubdeviceId}";

    public override TypedDiscoveredDevice Describe() =>
        ClimateKeys.Describe(SourceId, FriendlyName, null, null, MerossCanonicalMaps.ValvePresetTokens, battery: true, ClimateDirection.Heating);

    public override CanonicalDevice? Read(MerossSnapshot snapshot, DateTimeOffset observedAt)
    {
        var entry = Valve(snapshot);
        var temperature = entry.Child(MerossKeys.Temperature);
        if (entry is null || entry.Child(MerossKeys.ToggleX).Integer(MerossKeys.OnOff) is not { } onoff)
        {
            return null;
        }

        return new ClimateDevice(Id, SourceId, FriendlyName, true, observedAt,
            CurrentTemperature: MerossCanonicalMaps.Temperature(temperature.Number("room")),
            TargetTemperature: MerossCanonicalMaps.Temperature(temperature.Number("currentSet")),
            SetpointMin: MerossCanonicalMaps.Temperature(temperature.Number(MerossKeys.Min)),
            SetpointMax: MerossCanonicalMaps.Temperature(temperature.Number(MerossKeys.Max)),
            Mode: onoff != 0 ? ClimateModeTokens.Heat : ClimateModeTokens.SystemOff,
            RunningState: ClimateKeys.RunningState(onoff != 0, IsHeating(snapshot, temperature), ClimateDirection.Heating),
            Preset: MerossCanonicalMaps.ValvePreset(entry.Child(MerossKeys.Mode).Integer(MerossKeys.State)),
            BatteryLevel: Battery(snapshot));
    }

    public override IReadOnlyList<MerossRequest> Translate(DeviceCommand command, MerossSnapshot snapshot)
    {
        int? onoff = null;
        int? mode = null;
        int? custom = null;

        foreach (var value in command.Values)
        {
            switch (value.Key)
            {
                case ClimateKeys.Mode when ClimateKeys.ModeCommand(value, ClimateDirection.Heating) is { } on:
                    onoff = on ? 1 : 0;
                    break;
                case ClimateKeys.TargetTemperature when value.NumberValue is { } celsius:
                    mode = MerossCanonicalMaps.ValveCustomMode;
                    var limits = Valve(snapshot).Child(MerossKeys.Temperature);
                    custom = ClimateKeys.SetpointCommand(FriendlyName, celsius,
                        MerossCanonicalMaps.Temperature(limits.Number(MerossKeys.Min)),
                        MerossCanonicalMaps.Temperature(limits.Number(MerossKeys.Max)));
                    break;
                case ClimateKeys.Preset when value.TokenValue is { } token && MerossCanonicalMaps.ValvePresetCommand(token) is { } preset:
                    mode = preset;
                    onoff = 1;
                    break;
                default:
                    throw Unsupported(value);
            }
        }

        var requests = new List<MerossRequest>();
        Add(requests, MerossNamespaces.HubMts100Mode, MerossKeys.Mode, MerossKeys.State, mode);
        Add(requests, MerossNamespaces.HubMts100Temperature, MerossKeys.Temperature, "custom", custom);
        Add(requests, MerossNamespaces.HubToggleX, MerossKeys.ToggleX, MerossKeys.OnOff, onoff);
        return requests;
    }

    private JsonObject? Valve(MerossSnapshot snapshot) =>
        MerossJson.ById(snapshot.Entries(MerossNamespaces.HubMts100All, MerossKeys.All), SubdeviceId);

    private bool? IsHeating(MerossSnapshot snapshot, JsonObject? temperature)
    {
        var heating = temperature.Integer("heating") is { } reported ? reported != 0 : (bool?)null;
        if (heating == true || !kind.StartsWith("mts150", StringComparison.OrdinalIgnoreCase))
        {
            return heating;
        }

        var motor = Listed(snapshot).Child(kind);
        return motor.Number("motorTotalPath") > 0 && motor.Number("motorCurLocation") is { } location
            ? location > 0
            : null;
    }

    private void Add(List<MerossRequest> requests, string @namespace, string key, string member, int? value)
    {
        if (value is { } number)
        {
            requests.Add(new MerossRequest(@namespace, MerossMethods.Set, new JsonObject
            {
                [key] = new JsonArray(new JsonObject { [MerossKeys.Id] = SubdeviceId, [member] = number }),
            }));
        }
    }
}
