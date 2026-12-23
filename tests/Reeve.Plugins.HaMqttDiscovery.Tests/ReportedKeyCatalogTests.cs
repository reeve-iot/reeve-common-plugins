using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HaMqttDiscovery;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class ReportedKeyCatalogTests
{
    private const string OneKey = "k";

    [Theory]
    [MemberData(nameof(DeviceTypes))]
    public void Every_key_a_device_type_can_report_is_a_numeric_capability_the_catalog_declares_for_it(
        string typeName, TypedDiscoveredDevice device, IReadOnlyList<CanonicalCapabilityDescriptor> catalog)
    {
        var numeric = catalog.Where(c => c.Kind == CapabilityKind.Number).Select(c => c.Key).ToHashSet(StringComparer.Ordinal);

        var reported = HaReportedKeys.For(device, new HashSet<string>([OneKey], StringComparer.OrdinalIgnoreCase));

        reported.Should().NotBeNull();
        reported.Should().NotBeEmpty().And.OnlyContain(key => numeric.Contains(key),
            $"{typeName} may only name numeric capabilities the canonical catalog declares for its own type");
    }

    [Fact]
    public void A_device_type_with_numeric_capabilities_reports_at_least_one_of_them()
    {
        var sensor = HaReportedKeys.For(Sensor(), new HashSet<string>([OneKey], StringComparer.OrdinalIgnoreCase));

        sensor.Should().NotBeEmpty();
    }

    public static TheoryData<string, TypedDiscoveredDevice, IReadOnlyList<CanonicalCapabilityDescriptor>> DeviceTypes() =>
        new()
        {
            { "sensor", Sensor(), CanonicalCapabilityCatalog.Sensor },
            { "outlet", Outlet(), CanonicalCapabilityCatalog.Outlet },
            { "light", Light(), CanonicalCapabilityCatalog.Light },
            { "climate", Climate(), CanonicalCapabilityCatalog.Climate },
            { "cover", Cover(), CanonicalCapabilityCatalog.Cover },
            { "lock", Lock(), CanonicalCapabilityCatalog.Lock },
            { "smoke/co detector", SmokeCo(), CanonicalCapabilityCatalog.SmokeCoDetector },
            { "gas detector", GasDetector(), CanonicalCapabilityCatalog.GasDetector },
            { "fan", new DiscoveredFanDevice("f", "f", null, T, SpeedPercent: N), CanonicalCapabilityCatalog.Fan },
            { "valve", new DiscoveredValveDevice("v", "v", null, T, Position: N), CanonicalCapabilityCatalog.Valve },
            { "humidifier", new DiscoveredHumidifierDevice("h", "h", null, T, N, N), CanonicalCapabilityCatalog.Humidifier },
            { "water heater", new DiscoveredWaterHeaterDevice("w", "w", null, T, N, N), CanonicalCapabilityCatalog.WaterHeater },
            { "vacuum", new DiscoveredVacuumDevice("r", "r", null, BatteryLevel: N), CanonicalCapabilityCatalog.Vacuum },
        };

    private static DiscoveredToggleFeature T => new(OneKey, OneKey, IsControllable: false);

    private static DiscoveredNumericFeature N => new(OneKey, OneKey, IsControllable: false);

    private static TypedDiscoveredDevice Sensor() => new DiscoveredSensorDevice(
        "s", "s", null,
        Temperature: N, Humidity: N, Illuminance: N, BatteryLevel: N,
        Co2: N, Voc: N, Pm1: N, Pm25: N, Pm10: N, Formaldehyde: N, AirQualityIndex: N,
        SoilMoisture: N, Noise: N, UvIndex: N,
        Power: N, Energy: N, Voltage: N, Current: N, Pressure: N, LinkQuality: N);

    private static TypedDiscoveredDevice Outlet() => new DiscoveredOutletDevice(
        "o", "o", null, [], PowerWatts: N, VoltageVolts: N, CurrentAmperes: N, EnergyKWh: N);

    private static TypedDiscoveredDevice Light() => new DiscoveredLightDevice(
        "l", "l", null, new DiscoveredToggleFeature(OneKey, OneKey, IsControllable: false), Brightness: N, ColorTemperature: N, Transition: N)
    {
        EffectSpeed = N,
    };

    private static TypedDiscoveredDevice Climate() => new DiscoveredClimateDevice(
        "c", "c", null,
        CurrentTemperature: N, TargetTemperature: N, LocalTemperatureCalibration: N, Position: N,
        EcoTemperature: N, ComfortTemperature: N, AwayPresetTemperature: N, BoostTime: N, AwayPresetDays: N,
        HeatingSetpoint: N, CoolingSetpoint: N, CurrentHumidity: N, TargetHumidity: N, BatteryLevel: N);

    private static TypedDiscoveredDevice Cover() => new DiscoveredCoverDevice(
        "cv", "cv", null, Position: N, TiltAngle: N, TiltPercent: N);

    private static TypedDiscoveredDevice Lock() => new DiscoveredLockDevice(
        "lk", "lk", null, new DiscoveredEnumFeature(OneKey, OneKey, IsControllable: false, AllowedValues: []), BatteryLevel: N);

    private static TypedDiscoveredDevice SmokeCo() => new DiscoveredSmokeCoDetectorDevice(
        "sc", "sc", null, CoPpm: N, BatteryLevel: N);

    private static TypedDiscoveredDevice GasDetector() => new DiscoveredGasDetectorDevice(
        "g", "g", null, GasConcentration: N, BatteryLevel: N);
}
