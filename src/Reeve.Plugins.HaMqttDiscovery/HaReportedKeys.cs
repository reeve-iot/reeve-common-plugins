using System.Collections.Frozen;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HaMqttDiscovery;

internal static class HaReportedKeys
{
    public static readonly IReadOnlySet<string> None = FrozenSet<string>.Empty;

    public static IReadOnlySet<string>? For(TypedDiscoveredDevice discovered, IReadOnlySet<string>? reportedStateKeys)
    {
        if (reportedStateKeys is null) return null;
        if (reportedStateKeys.Count == 0) return None;

        HashSet<string>? keys = null;
        switch (discovered)
        {
            case DiscoveredSensorDevice d:
                Add(ref keys, reportedStateKeys, d.Temperature, "sensor.temperature");
                Add(ref keys, reportedStateKeys, d.Humidity, "sensor.humidity");
                Add(ref keys, reportedStateKeys, d.Illuminance, "sensor.illuminance");
                Add(ref keys, reportedStateKeys, d.BatteryLevel, "sensor.batteryLevel");
                Add(ref keys, reportedStateKeys, d.Co2, "sensor.co2");
                Add(ref keys, reportedStateKeys, d.Voc, "sensor.voc");
                Add(ref keys, reportedStateKeys, d.Pm1, "sensor.pm1");
                Add(ref keys, reportedStateKeys, d.Pm25, "sensor.pm25");
                Add(ref keys, reportedStateKeys, d.Pm10, "sensor.pm10");
                Add(ref keys, reportedStateKeys, d.AirQualityIndex, "sensor.airQualityIndex");
                Add(ref keys, reportedStateKeys, d.Noise, "sensor.noise");
                Add(ref keys, reportedStateKeys, d.Power, "sensor.power");
                Add(ref keys, reportedStateKeys, d.Energy, "sensor.energy");
                Add(ref keys, reportedStateKeys, d.Voltage, "sensor.voltage");
                Add(ref keys, reportedStateKeys, d.Current, "sensor.current");
                break;
            case DiscoveredOutletDevice d:
                Add(ref keys, reportedStateKeys, d.PowerWatts, "outlet.power.power");
                Add(ref keys, reportedStateKeys, d.EnergyKWh, "outlet.power.energy");
                Add(ref keys, reportedStateKeys, d.VoltageVolts, "outlet.power.voltage");
                Add(ref keys, reportedStateKeys, d.CurrentAmperes, "outlet.power.current");
                break;
            case DiscoveredLightDevice d:
                Add(ref keys, reportedStateKeys, d.Brightness, "light.brightness");
                Add(ref keys, reportedStateKeys, d.ColorTemperature, "light.colorTemperature");
                break;
            case DiscoveredClimateDevice d:
                Add(ref keys, reportedStateKeys, d.CurrentTemperature, "climate.currentTemperature");
                Add(ref keys, reportedStateKeys, d.TargetTemperature, "climate.targetTemperature");
                Add(ref keys, reportedStateKeys, d.HeatingSetpoint, "climate.heatingSetpoint");
                Add(ref keys, reportedStateKeys, d.CoolingSetpoint, "climate.coolingSetpoint");
                break;
            case DiscoveredFanDevice d:
                Add(ref keys, reportedStateKeys, d.SpeedPercent, "fan.percent");
                break;
            case DiscoveredValveDevice d:
                Add(ref keys, reportedStateKeys, d.Position, "valve.position");
                break;
            case DiscoveredHumidifierDevice d:
                Add(ref keys, reportedStateKeys, d.CurrentHumidity, "humidifier.currentHumidity");
                Add(ref keys, reportedStateKeys, d.TargetHumidity, "humidifier.targetHumidity");
                break;
            case DiscoveredWaterHeaterDevice d:
                Add(ref keys, reportedStateKeys, d.CurrentTemperature, "waterheater.currentTemperature");
                Add(ref keys, reportedStateKeys, d.TargetTemperature, "waterheater.targetTemperature");
                break;
            case DiscoveredVacuumDevice d:
                Add(ref keys, reportedStateKeys, d.BatteryLevel, "vacuum.batteryLevel");
                break;
            case DiscoveredCoverDevice d:
                Add(ref keys, reportedStateKeys, d.Position, "cover.position");
                break;
            case DiscoveredLockDevice d:
                Add(ref keys, reportedStateKeys, d.BatteryLevel, "lock.batteryLevel");
                break;
            case DiscoveredSmokeCoDetectorDevice d:
                Add(ref keys, reportedStateKeys, d.CoPpm, "smokecodetector.coPpm");
                Add(ref keys, reportedStateKeys, d.BatteryLevel, "smokecodetector.batteryLevel");
                break;
            case DiscoveredGasDetectorDevice d:
                Add(ref keys, reportedStateKeys, d.GasConcentration, "gasdetector.gasConcentration");
                Add(ref keys, reportedStateKeys, d.BatteryLevel, "gasdetector.batteryLevel");
                break;
            default:
                break;
        }

        return keys ?? None;
    }

    private static void Add(
        ref HashSet<string>? keys, IReadOnlySet<string> reportedStateKeys, DiscoveredNumericFeature? feature, string canonicalKey)
    {
        if (feature is not null && reportedStateKeys.Contains(feature.StateKey))
        {
            (keys ??= new HashSet<string>(StringComparer.Ordinal)).Add(canonicalKey);
        }
    }
}
