using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Meross.Protocol;

namespace Reeve.Plugins.Meross.Devices;

internal static class ClimateKeys
{
    public const string Mode = "climate.mode";
    public const string TargetTemperature = "climate.targetTemperature";
    public const string Preset = "climate.preset";
    public const double Step = 0.5;

    public static readonly string[] Modes = [ClimateModeTokens.SystemOff, ClimateModeTokens.Heat];
    public static readonly string[] RunningStates = [ClimateRunningStateTokens.Idle, ClimateRunningStateTokens.Heat];

    public static DiscoveredClimateDevice Describe(
        string sourceId, string friendlyName, double? min, double? max, IReadOnlyCollection<string> presets, bool battery) =>
        new(sourceId, friendlyName, null,
            CurrentTemperature: new DiscoveredNumericFeature("currentTemperature", "Current Temperature", false, Unit: "°C"),
            TargetTemperature: new DiscoveredNumericFeature("targetTemperature", "Target Temperature", true, min, max, Step, "°C"),
            Mode: new DiscoveredEnumFeature("mode", "Mode", true, Modes),
            RunningState: new DiscoveredEnumFeature("runningState", "Running State", false, RunningStates),
            Preset: new DiscoveredEnumFeature("preset", "Preset", true, presets),
            BatteryLevel: battery ? new DiscoveredNumericFeature("battery", "Battery", false, 0, 100, 1, "%") : null);

    public static bool? ModeCommand(DeviceCommandValue value) => value.TokenValue switch
    {
        ClimateModeTokens.Heat => true,
        ClimateModeTokens.SystemOff => false,
        _ => null,
    };
}

internal sealed class ThermostatUnit(string sourceId, string friendlyName, int channel, double? min, double? max)
    : MerossUnit(sourceId, friendlyName)
{
    public override string Signature => $"thermostat:{channel}:{min}:{max}";

    public override TypedDiscoveredDevice Describe() =>
        ClimateKeys.Describe(SourceId, FriendlyName, min, max, MerossCanonicalMaps.ThermostatPresetTokens, battery: false);

    public override CanonicalDevice? Read(MerossSnapshot snapshot, DateTimeOffset observedAt)
    {
        var mode = MerossJson.ByChannel(snapshot.Digest.Child("thermostat")?["mode"], channel);
        if (mode.Integer("onoff") is not { } onoff)
        {
            return null;
        }

        return new ClimateDevice(Id, SourceId, FriendlyName, true, observedAt,
            CurrentTemperature: MerossCanonicalMaps.Temperature(mode.Number("currentTemp")),
            TargetTemperature: MerossCanonicalMaps.Temperature(mode.Number("targetTemp")),
            SetpointMin: MerossCanonicalMaps.Temperature(mode.Number("min")),
            SetpointMax: MerossCanonicalMaps.Temperature(mode.Number("max")),
            Mode: onoff != 0 ? ClimateModeTokens.Heat : ClimateModeTokens.SystemOff,
            RunningState: onoff != 0 && mode.Integer("state") == 1 ? ClimateRunningStateTokens.Heat : ClimateRunningStateTokens.Idle,
            Preset: MerossCanonicalMaps.ThermostatPreset(mode.Integer("mode")));
    }

    public override IReadOnlyList<MerossRequest> Translate(DeviceCommand command, MerossSnapshot snapshot)
    {
        var change = new JsonObject { ["channel"] = channel };
        foreach (var value in command.Values)
        {
            switch (value.Key)
            {
                case ClimateKeys.Mode when ClimateKeys.ModeCommand(value) is { } on:
                    change["onoff"] = on ? 1 : 0;
                    break;
                case ClimateKeys.TargetTemperature when value.NumberValue is { } celsius:
                    change["mode"] = MerossCanonicalMaps.ThermostatManualMode;
                    change["manualTemp"] = MerossCanonicalMaps.TemperatureCommand(celsius);
                    break;
                case ClimateKeys.Preset when value.TokenValue is { } token && MerossCanonicalMaps.ThermostatPresetCommand(token) is { } mode:
                    change["mode"] = mode;
                    change["onoff"] = 1;
                    break;
                default:
                    throw Unsupported(value);
            }
        }

        return change.Count == 1
            ? []
            : [new MerossRequest(MerossNamespaces.ThermostatMode, MerossMethods.Set, new JsonObject { ["mode"] = new JsonArray(change) })];
    }
}

internal sealed class HubValveUnit(string sourceId, string friendlyName, string subdeviceId)
    : MerossUnit(sourceId, friendlyName)
{
    public override string Signature => $"valve:{subdeviceId}";

    public override TypedDiscoveredDevice Describe() =>
        ClimateKeys.Describe(SourceId, FriendlyName, null, null, MerossCanonicalMaps.ValvePresetTokens, battery: true);

    public override CanonicalDevice? Read(MerossSnapshot snapshot, DateTimeOffset observedAt)
    {
        var entry = MerossJson.ById(snapshot.Entries(MerossNamespaces.HubMts100All, "all"), subdeviceId);
        var temperature = entry.Child("temperature");
        if (entry is null || entry.Child("togglex").Integer("onoff") is not { } onoff)
        {
            return null;
        }

        return new ClimateDevice(Id, SourceId, FriendlyName, HubSubdevice.IsOnline(snapshot, subdeviceId), observedAt,
            CurrentTemperature: MerossCanonicalMaps.Temperature(temperature.Number("room")),
            TargetTemperature: MerossCanonicalMaps.Temperature(temperature.Number("currentSet")),
            SetpointMin: MerossCanonicalMaps.Temperature(temperature.Number("min")),
            SetpointMax: MerossCanonicalMaps.Temperature(temperature.Number("max")),
            Mode: onoff != 0 ? ClimateModeTokens.Heat : ClimateModeTokens.SystemOff,
            RunningState: onoff != 0 && temperature.Integer("heating") == 1
                ? ClimateRunningStateTokens.Heat
                : ClimateRunningStateTokens.Idle,
            Preset: MerossCanonicalMaps.ValvePreset(entry.Child("mode").Integer("state")),
            BatteryLevel: HubSubdevice.Battery(snapshot, subdeviceId));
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
                case ClimateKeys.Mode when ClimateKeys.ModeCommand(value) is { } on:
                    onoff = on ? 1 : 0;
                    break;
                case ClimateKeys.TargetTemperature when value.NumberValue is { } celsius:
                    mode = MerossCanonicalMaps.ValveCustomMode;
                    custom = MerossCanonicalMaps.TemperatureCommand(celsius);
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
        Add(requests, MerossNamespaces.HubMts100Mode, "mode", "state", mode);
        Add(requests, MerossNamespaces.HubMts100Temperature, "temperature", "custom", custom);
        Add(requests, MerossNamespaces.HubToggleX, "togglex", "onoff", onoff);
        return requests;
    }

    private void Add(List<MerossRequest> requests, string @namespace, string key, string member, int? value)
    {
        if (value is { } number)
        {
            requests.Add(new MerossRequest(@namespace, MerossMethods.Set, new JsonObject
            {
                [key] = new JsonArray(new JsonObject { ["id"] = subdeviceId, [member] = number }),
            }));
        }
    }
}
