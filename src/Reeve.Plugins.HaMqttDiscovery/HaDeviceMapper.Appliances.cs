using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HaMqttDiscovery;

public static partial class HaDeviceMapper
{
    private const string ValveComponent = "valve";
    private const string HumidifierComponent = "humidifier";
    private const string WaterHeaterComponent = "water_heater";
    private const string VacuumComponent = "vacuum";
    private const string AlarmPanelComponent = "alarm_control_panel";

    private static readonly string[] DefaultWaterHeaterModes = ["off", "eco", "electric", "gas", "heat_pump", "high_demand", "performance"];

    private static readonly string[] DefaultVacuumFeatures = ["start", "stop", "return_home"];

    private static TypedDiscoveredDevice? MapAppliance(
        string sourceId, string friendlyName, string sourceTopic, IReadOnlyList<HaComponentConfig> components,
        Func<string, IReadOnlyCollection<DiscoveredUnmappedProperty>> unmappedBeside)
    {
        foreach (var component in components)
        {
            IReadOnlyCollection<DiscoveredUnmappedProperty>? Unmapped() =>
                unmappedBeside(component.ComponentType) is { Count: > 0 } properties ? properties : null;

            TypedDiscoveredDevice? device = component.ComponentType switch
            {
                ValveComponent => MapValve(sourceId, friendlyName, sourceTopic, component, Unmapped()),
                HumidifierComponent => MapHumidifier(sourceId, friendlyName, sourceTopic, component, Unmapped()),
                WaterHeaterComponent => MapWaterHeater(sourceId, friendlyName, sourceTopic, component, Unmapped()),
                VacuumComponent => MapVacuum(sourceId, friendlyName, sourceTopic, component, Unmapped()),
                AlarmPanelComponent => new DiscoveredAlarmControlPanelDevice(sourceId, friendlyName, sourceTopic,
                    new DiscoveredEnumFeature(StateKey, StateLabel, IsControllable: false, AlarmControlPanelStateTokens.All),
                    UnmappedProperties: Unmapped()),
                _ => null,
            };
            if (device is not null)
                return device;
        }

        return null;
    }

    private static DiscoveredValveDevice MapValve(
        string sourceId, string friendlyName, string sourceTopic, HaComponentConfig valve, IReadOnlyCollection<DiscoveredUnmappedProperty>? unmapped)
    {
        var writable = valve.CommandTopic != null;
        return new DiscoveredValveDevice(sourceId, friendlyName, sourceTopic,
            new DiscoveredToggleFeature("is_open", "Open", writable),
            Position: valve.ReportsPosition ? new DiscoveredNumericFeature("position", "Position", writable, 0, 100, 1, "%") : null,
            UnmappedProperties: unmapped);
    }

    private static DiscoveredHumidifierDevice MapHumidifier(
        string sourceId, string friendlyName, string sourceTopic, HaComponentConfig humidifier, IReadOnlyCollection<DiscoveredUnmappedProperty>? unmapped)
    {
        var deviceClass = HumidifierDeviceClassTokens.All.FirstOrDefault(token => string.Equals(token, humidifier.DeviceClass, StringComparison.OrdinalIgnoreCase));
        return new DiscoveredHumidifierDevice(sourceId, friendlyName, sourceTopic,
            new DiscoveredToggleFeature(StateKey, StateLabel, humidifier.CommandTopic != null),
            CurrentHumidity: humidifier.CurrentHumidityTopic != null
                ? new DiscoveredNumericFeature("current_humidity", "Current Humidity", false, 0, 100, null, "%")
                : null,
            TargetHumidity: humidifier.TargetHumidityCommandTopic != null || humidifier.TargetHumidityStateTopic != null
                ? new DiscoveredNumericFeature("target_humidity", "Target Humidity", humidifier.TargetHumidityCommandTopic != null,
                    humidifier.MinHumidity ?? 0, humidifier.MaxHumidity ?? 100, 1, "%")
                : null,
            Mode: MapMode(humidifier, humidifier.Modes),
            DeviceClass: deviceClass is null ? null : new DiscoveredEnumFeature("device_class", "Device Class", false, [deviceClass]),
            UnmappedProperties: unmapped);
    }

    private static DiscoveredWaterHeaterDevice MapWaterHeater(
        string sourceId, string friendlyName, string sourceTopic, HaComponentConfig heater, IReadOnlyCollection<DiscoveredUnmappedProperty>? unmapped)
    {
        var fahrenheit = heater.IsFahrenheit;
        var unit = fahrenheit ? "°F" : "°C";
        return new DiscoveredWaterHeaterDevice(sourceId, friendlyName, sourceTopic,
            new DiscoveredToggleFeature("power", StateLabel, heater.PowerCommandTopic != null),
            CurrentTemperature: heater.CurrentTemperatureTopic != null
                ? new DiscoveredNumericFeature("current_temperature", "Current Temperature", false, Unit: unit)
                : null,
            TargetTemperature: heater.TemperatureCommandTopic != null || heater.TemperatureStateTopic != null
                ? new DiscoveredNumericFeature(TemperatureFeature, "Target Temperature", heater.TemperatureCommandTopic != null,
                    HaTemperature.RangeToCelsius(heater.MinTemp, fahrenheit), HaTemperature.RangeToCelsius(heater.MaxTemp, fahrenheit),
                    fahrenheit ? null : heater.TempStep, unit)
                : null,
            Mode: MapMode(heater, heater.Modes ?? DefaultWaterHeaterModes),
            UnmappedProperties: unmapped);
    }

    private static DiscoveredEnumFeature? MapMode(HaComponentConfig component, IReadOnlyList<string>? modes) =>
        (component.ModeCommandTopic != null || component.ModeStateTopic != null) && modes is { Count: > 0 }
            ? new DiscoveredEnumFeature("mode", "Mode", component.ModeCommandTopic != null, modes)
            : null;

    private static DiscoveredVacuumDevice MapVacuum(
        string sourceId, string friendlyName, string sourceTopic, HaComponentConfig vacuum, IReadOnlyCollection<DiscoveredUnmappedProperty>? unmapped)
    {
        var commands = vacuum.CommandTopic != null ? VacuumCommands(vacuum).Keys.ToArray() : [];
        return new DiscoveredVacuumDevice(sourceId, friendlyName, sourceTopic,
            Activity: vacuum.StateTopic != null ? new DiscoveredEnumFeature(StateKey, StateLabel, false, VacuumActivityTokens.All) : null,
            Command: commands.Length > 0 ? new DiscoveredEnumFeature("command", "Command", true, commands) : null,
            FanSpeed: vacuum.FanSpeedList is { Count: > 0 } speeds
                ? new DiscoveredEnumFeature("fan_speed", "Fan Speed", vacuum.SetFanSpeedTopic != null, speeds)
                : null,
            BatteryLevel: vacuum.SupportedFeatures?.Contains(BatteryFeature) == true
                ? new DiscoveredNumericFeature("battery_level", BatteryLevelName, false, 0, 100, null, "%")
                : null,
            UnmappedProperties: unmapped);
    }

    /// <summary>The commands a vacuum supports, each with the payload that stands for it.</summary>
    public static IReadOnlyDictionary<string, string> VacuumCommands(HaComponentConfig vacuum)
    {
        var features = vacuum.SupportedFeatures ?? DefaultVacuumFeatures;
        (string Feature, string Token, string Payload)[] commands =
        [
            ("start", VacuumCommandTokens.Start, vacuum.PayloadStart ?? "start"),
            ("pause", VacuumCommandTokens.Pause, vacuum.PayloadPause ?? "pause"),
            ("stop", VacuumCommandTokens.Stop, vacuum.PayloadStop ?? "stop"),
            ("return_home", VacuumCommandTokens.ReturnToBase, vacuum.PayloadReturnToBase ?? "return_to_base"),
            ("locate", VacuumCommandTokens.Locate, vacuum.PayloadLocate ?? "locate"),
        ];
        return commands.Where(command => features.Contains(command.Feature))
            .ToDictionary(command => command.Token, command => command.Payload, StringComparer.Ordinal);
    }
}
