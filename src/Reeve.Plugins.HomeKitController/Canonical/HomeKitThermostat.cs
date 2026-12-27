using System.Globalization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController.Canonical;

internal sealed class HomeKitThermostat : HomeKitDevice
{
    private const string ModeKey = "climate.mode";
    private const string TargetTemperatureKey = "climate.targetTemperature";
    private const string HeatingSetpointKey = "climate.heatingSetpoint";
    private const string CoolingSetpointKey = "climate.coolingSetpoint";
    private const string TargetHumidityKey = "climate.targetHumidity";

    private const int TargetOff = 0;

    private static readonly (int Wire, string Token)[] Modes =
    [
        (TargetOff, ClimateModeTokens.SystemOff),
        (1, ClimateModeTokens.Heat),
        (2, ClimateModeTokens.Cool),
        (3, ClimateModeTokens.Auto),
    ];

    private static readonly Dictionary<string, int> ModeWire = Modes.ToDictionary(mode => mode.Token, mode => mode.Wire);

    private readonly HapCharacteristic? currentState;
    private readonly HapCharacteristic? targetState;
    private readonly HapCharacteristic? currentTemperature;
    private readonly HapCharacteristic? targetTemperature;
    private readonly HapCharacteristic? heatingThreshold;
    private readonly HapCharacteristic? coolingThreshold;
    private readonly HapCharacteristic? currentHumidity;
    private readonly HapCharacteristic? targetHumidity;

    public HomeKitThermostat(HomeKitAccessoryContext accessory, HapService service, string name)
        : base(accessory, service.Iid.ToString(CultureInfo.InvariantCulture), name)
    {
        currentState = Watch(service, HapCharacteristicType.CurrentHeatingCoolingState);
        targetState = Watch(service, HapCharacteristicType.TargetHeatingCoolingState);
        currentTemperature = Watch(service, HapCharacteristicType.CurrentTemperature);
        targetTemperature = Watch(service, HapCharacteristicType.TargetTemperature);
        heatingThreshold = Watch(service, HapCharacteristicType.HeatingThresholdTemperature);
        coolingThreshold = Watch(service, HapCharacteristicType.CoolingThresholdTemperature);
        currentHumidity = Watch(service, HapCharacteristicType.CurrentRelativeHumidity);
        targetHumidity = Watch(service, HapCharacteristicType.TargetRelativeHumidity);
    }

    public override TypedDiscoveredDevice Describe(HapValues values) =>
        new DiscoveredClimateDevice(
            SourceId, Name, SourceTopic: null,
            CurrentTemperature: currentTemperature is null
                ? null
                : new DiscoveredNumericFeature("current_temperature", "Current temperature", IsControllable: false, Unit: "°C"),
            TargetTemperature: Setpoint(targetTemperature, "target_temperature", "Target temperature"),
            Mode: targetState is null
                ? null
                : new DiscoveredEnumFeature("mode", "Mode", targetState.Writable,
                    Modes.Where(mode => InRange(targetState, mode.Wire)).Select(mode => mode.Token).ToList()),
            RunningState: currentState is null
                ? null
                : new DiscoveredEnumFeature("running_state", "Running state", IsControllable: false,
                    [ClimateRunningStateTokens.Idle, ClimateRunningStateTokens.Heat, ClimateRunningStateTokens.Cool]),
            BatteryLow: BatteryLowFeature(),
            UnmappedProperties: DescribeInformation(values),
            HeatingSetpoint: Setpoint(heatingThreshold, "heating_setpoint", "Heating setpoint"),
            CoolingSetpoint: Setpoint(coolingThreshold, "cooling_setpoint", "Cooling setpoint"),
            CurrentHumidity: currentHumidity is null
                ? null
                : new DiscoveredNumericFeature("current_humidity", "Current humidity", IsControllable: false, 0, 100, Unit: "%"),
            TargetHumidity: targetHumidity is null
                ? null
                : new DiscoveredNumericFeature("target_humidity", "Target humidity", targetHumidity.Writable,
                    targetHumidity.MinValue ?? 0, targetHumidity.MaxValue ?? 100, targetHumidity.MinStep ?? 1, "%"),
            BatteryLevel: BatteryLevelFeature());

    public override CanonicalDevice? BuildState(HapValues values, bool online, DateTimeOffset observedAt) =>
        CanonicalDeviceBuilder.Climate(Id, SourceId, Name).Online(online).LastUpdated(observedAt)
            .WithMode(ModeToken(values.Int(targetState)))
            .WithRunningState((values.Int(targetState) == TargetOff ? TargetOff : values.Int(currentState)) switch
            {
                TargetOff => ClimateRunningStateTokens.Idle,
                1 => ClimateRunningStateTokens.Heat,
                2 => ClimateRunningStateTokens.Cool,
                _ => null,
            })
            .WithCurrentTemperatureCelsius(values.Number(currentTemperature))
            .WithTargetTemperatureCelsius(values.Number(targetTemperature))
            .WithHeatingSetpointCelsius(values.Number(heatingThreshold))
            .WithCoolingSetpointCelsius(values.Number(coolingThreshold))
            .WithCurrentHumidityPercent(values.Number(currentHumidity))
            .WithTargetHumidityPercent(values.Number(targetHumidity))
            .WithBatteryLow(BatteryLow(values))
            .AddUnmapped(InformationState(values))
            .Build() with { BatteryLevel = BatteryLevel(values) };

    public override IReadOnlyList<HapWrite> Translate(DeviceCommand command)
    {
        var translation = new CommandTranslation(command, Name);
        translation.Token(ModeKey, targetState, ModeWire);
        translation.Number(TargetTemperatureKey, targetTemperature);
        translation.Number(HeatingSetpointKey, heatingThreshold);
        translation.Number(CoolingSetpointKey, coolingThreshold);
        translation.Number(TargetHumidityKey, targetHumidity);
        return translation.Complete();
    }

    private static string? ModeToken(int? wire)
    {
        foreach (var mode in Modes)
        {
            if (mode.Wire == wire)
            {
                return mode.Token;
            }
        }

        return null;
    }

    private static bool InRange(HapCharacteristic characteristic, int value) =>
        characteristic.Allows(value)
        && (characteristic.MinValue is not { } min || value >= min)
        && (characteristic.MaxValue is not { } max || value <= max);

    private static DiscoveredNumericFeature? Setpoint(HapCharacteristic? characteristic, string key, string name) =>
        characteristic is null
            ? null
            : new DiscoveredNumericFeature(key, name, characteristic.Writable,
                characteristic.MinValue, characteristic.MaxValue, characteristic.MinStep, "°C");
}
