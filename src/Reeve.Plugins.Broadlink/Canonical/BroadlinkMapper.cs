using System.Globalization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using Reeve.PluginAuthoring.Units;
using Reeve.Plugins.Broadlink.Devices;

namespace Reeve.Plugins.Broadlink.Canonical;

internal enum BroadlinkKind
{
    Outlet,
    Sensor,
    Remote,
}

internal static class BroadlinkMapper
{
    private const string KilowattHours = "kWh";

    private static readonly string[] LightLevels = ["dark", "dim", "normal", "bright"];
    private static readonly string[] AirQualityLevels = ["excellent", "good", "normal", "bad"];
    private static readonly string[] NoiseLevels = ["quiet", "normal", "noisy"];

    public static BroadlinkKind? KindOf(BroadlinkFamily family) => family switch
    {
        BroadlinkFamily.Sp2 or BroadlinkFamily.Sp2s or BroadlinkFamily.Sp3 or BroadlinkFamily.Sp3s or BroadlinkFamily.Sp4
            or BroadlinkFamily.Sp4b or BroadlinkFamily.Mp1 or BroadlinkFamily.Mp1s or BroadlinkFamily.Bg1 => BroadlinkKind.Outlet,
        BroadlinkFamily.A1 or BroadlinkFamily.A2 => BroadlinkKind.Sensor,
        BroadlinkFamily.RmMini or BroadlinkFamily.RmPro or BroadlinkFamily.RmMiniB or BroadlinkFamily.Rm4Mini
            or BroadlinkFamily.Rm4Pro or BroadlinkFamily.Rm5Plus => BroadlinkKind.Remote,
        _ => null,
    };

    public static bool HasRadio(BroadlinkFamily family) => family is BroadlinkFamily.RmPro or BroadlinkFamily.Rm4Pro;

    public static int ChannelCount(BroadlinkFamily family) => family switch
    {
        BroadlinkFamily.Mp1 or BroadlinkFamily.Mp1s => 4,
        BroadlinkFamily.Bg1 => 2,
        _ => KindOf(family) == BroadlinkKind.Outlet ? 1 : 0,
    };

    public static IReadOnlySet<string> ReportedMetrics(BroadlinkFamily family, BroadlinkReading reading)
    {
        var zeroMeansAbsent = family is BroadlinkFamily.Rm4Mini or BroadlinkFamily.Rm4Pro;
        var metrics = new HashSet<string>(StringComparer.Ordinal);
        Add(BroadlinkKeys.Power, reading.PowerWatts);
        Add(BroadlinkKeys.Voltage, reading.Volts);
        Add(BroadlinkKeys.Current, reading.Amperes);
        Add(BroadlinkKeys.Energy, reading.EnergyKilowattHours);
        Add(BroadlinkKeys.Overload, reading.OverloadAmperes);
        Add(BroadlinkKeys.Temperature, reading.TemperatureCelsius);
        Add(BroadlinkKeys.Humidity, reading.HumidityPercent);
        Add(BroadlinkKeys.Pm1, reading.Pm1);
        Add(BroadlinkKeys.Pm25, reading.Pm25);
        Add(BroadlinkKeys.Pm10, reading.Pm10);
        Add(BroadlinkKeys.Light, reading.LightLevel);
        Add(BroadlinkKeys.AirQuality, reading.AirQualityLevel);
        Add(BroadlinkKeys.Noise, reading.NoiseLevel);
        return metrics;

        void Add(string key, double? value)
        {
            if (value is { } present && !(zeroMeansAbsent && present == 0))
            {
                metrics.Add(key);
            }
        }
    }

    public static TypedDiscoveredDevice Describe(
        BroadlinkFamily family, string sourceId, string friendlyName, IReadOnlySet<string> metrics,
        IReadOnlyCollection<string> codeNames)
    {
        switch (KindOf(family))
        {
            case BroadlinkKind.Outlet:
            {
                var count = ChannelCount(family);
                var channels = Enumerable.Range(1, count)
                    .Select(n => new DiscoveredSwitchChannel(
                        n, count == 1 ? "Socket" : $"Socket {n}", BroadlinkKeys.ChannelState(n), IsControllable: true))
                    .ToList();
                return new DiscoveredOutletDevice(
                    sourceId, friendlyName, SourceTopic: null, channels,
                    PowerWatts: Numeric(metrics, BroadlinkKeys.Power, "Power", "W"),
                    VoltageVolts: Numeric(metrics, BroadlinkKeys.Voltage, "Voltage", "V"),
                    CurrentAmperes: Numeric(metrics, BroadlinkKeys.Current, "Current", "A"),
                    EnergyKWh: Numeric(metrics, BroadlinkKeys.Energy, "Energy", KilowattHours),
                    UnmappedProperties: metrics.Contains(BroadlinkKeys.Overload)
                        ? [new DiscoveredUnmappedProperty(BroadlinkKeys.Overload, "Overload", IsControllable: false, "number", Unit: "A")]
                        : null);
            }
            case BroadlinkKind.Sensor:
                return new DiscoveredSensorDevice(
                    sourceId, friendlyName, SourceTopic: null,
                    Temperature: Numeric(metrics, BroadlinkKeys.Temperature, "Temperature", "°C"),
                    Humidity: Numeric(metrics, BroadlinkKeys.Humidity, "Humidity", "%"),
                    Pm1: Numeric(metrics, BroadlinkKeys.Pm1, "PM1", "µg/m³"),
                    Pm25: Numeric(metrics, BroadlinkKeys.Pm25, "PM2.5", "µg/m³"),
                    Pm10: Numeric(metrics, BroadlinkKeys.Pm10, "PM10", "µg/m³"),
                    UnmappedProperties: LevelDescriptors(metrics));
            case BroadlinkKind.Remote:
                return new DiscoveredSensorDevice(
                    sourceId, friendlyName, SourceTopic: null,
                    Temperature: Numeric(metrics, BroadlinkKeys.Temperature, "Temperature", "°C"),
                    Humidity: Numeric(metrics, BroadlinkKeys.Humidity, "Humidity", "%"),
                    UnmappedProperties:
                    [
                        new DiscoveredUnmappedProperty(
                            BroadlinkKeys.SendCommand, "Send learned code", IsControllable: true, "enum",
                            AllowedValues: codeNames,
                            Description: "Write the name of a learned code to transmit it."),
                        new DiscoveredUnmappedProperty(
                            BroadlinkKeys.SendCode, "Send raw code", IsControllable: true, "string",
                            Description: "Write a Broadlink code in base64 to transmit it."),
                    ]);
            default:
                throw new NotSupportedException($"The {family} family is not supported.");
        }
    }

    public static CanonicalDevice State(
        BroadlinkFamily family, Guid deviceId, string sourceId, string friendlyName, BroadlinkReading reading,
        IReadOnlySet<string> metrics, IReadOnlyCollection<string> codeNames, DateTimeOffset observedAt)
    {
        switch (KindOf(family))
        {
            case BroadlinkKind.Outlet:
            {
                var count = ChannelCount(family);
                if (reading.Channels.Count != count)
                {
                    throw new InvalidOperationException($"A {family} reading must carry {count} socket states.");
                }

                var builder = CanonicalDeviceBuilder.Outlet(deviceId, sourceId, friendlyName).Online().LastUpdated(observedAt);
                for (var n = 1; n <= count; n++)
                {
                    builder.AddChannel(n, reading.Channels[n - 1], label: count == 1 ? "Socket" : $"Socket {n}");
                }

                var watts = Declared(metrics, BroadlinkKeys.Power, reading.PowerWatts);
                var wattHours = PowerMetricConverters.EnergyToWattHours(
                    Declared(metrics, BroadlinkKeys.Energy, reading.EnergyKilowattHours), KilowattHours);
                var volts = Declared(metrics, BroadlinkKeys.Voltage, reading.Volts);
                var amperes = Declared(metrics, BroadlinkKeys.Current, reading.Amperes);
                if (watts.HasValue || wattHours.HasValue || volts.HasValue || amperes.HasValue)
                {
                    builder.WithPower(watts, wattHours, volts, amperes);
                }

                if (metrics.Contains(BroadlinkKeys.Overload))
                {
                    builder.AddUnmapped(new CanonicalUnmappedProperty(
                        BroadlinkKeys.Overload, UnmappedPropertyValueType.Number,
                        reading.OverloadAmperes?.ToString(CultureInfo.InvariantCulture), "Overload", Unit: "A"));
                }

                return builder.Build();
            }
            case BroadlinkKind.Sensor:
                return CanonicalDeviceBuilder.Sensor(deviceId, sourceId, friendlyName).Online().LastUpdated(observedAt)
                    .WithTemperature(Declared(metrics, BroadlinkKeys.Temperature, reading.TemperatureCelsius))
                    .WithHumidity(Declared(metrics, BroadlinkKeys.Humidity, reading.HumidityPercent))
                    .WithPm1(Declared(metrics, BroadlinkKeys.Pm1, reading.Pm1))
                    .WithPm25(Declared(metrics, BroadlinkKeys.Pm25, reading.Pm25))
                    .WithPm10(Declared(metrics, BroadlinkKeys.Pm10, reading.Pm10))
                    .AddUnmapped(LevelStates(metrics, reading))
                    .Build();
            case BroadlinkKind.Remote:
                return CanonicalDeviceBuilder.Sensor(deviceId, sourceId, friendlyName).Online().LastUpdated(observedAt)
                    .WithTemperature(Declared(metrics, BroadlinkKeys.Temperature, reading.TemperatureCelsius))
                    .WithHumidity(Declared(metrics, BroadlinkKeys.Humidity, reading.HumidityPercent))
                    .AddUnmapped(
                    [
                        new CanonicalUnmappedProperty(
                            BroadlinkKeys.SendCommand, UnmappedPropertyValueType.Enum, CurrentValue: null, "Send learned code",
                            AllowedValues: codeNames.ToList(), Writable: true,
                            Description: "Write the name of a learned code to transmit it."),
                        new CanonicalUnmappedProperty(
                            BroadlinkKeys.SendCode, UnmappedPropertyValueType.String, CurrentValue: null, "Send raw code",
                            Writable: true, Description: "Write a Broadlink code in base64 to transmit it."),
                    ])
                    .Build();
            default:
                throw new NotSupportedException($"The {family} family is not supported.");
        }
    }

    internal static string? LevelName(string key, int? level)
    {
        var names = key switch
        {
            BroadlinkKeys.Light => LightLevels,
            BroadlinkKeys.AirQuality => AirQualityLevels,
            _ => NoiseLevels,
        };
        return level is { } index && index >= 0 && index < names.Length ? names[index] : null;
    }

    private static List<DiscoveredUnmappedProperty>? LevelDescriptors(IReadOnlySet<string> metrics)
    {
        var properties = new List<DiscoveredUnmappedProperty>();
        AddLevel(BroadlinkKeys.Light, "Light", LightLevels);
        AddLevel(BroadlinkKeys.AirQuality, "Air quality", AirQualityLevels);
        AddLevel(BroadlinkKeys.Noise, "Noise", NoiseLevels);
        return properties.Count > 0 ? properties : null;

        void AddLevel(string key, string name, string[] levels)
        {
            if (metrics.Contains(key))
            {
                properties.Add(new DiscoveredUnmappedProperty(key, name, IsControllable: false, "enum", AllowedValues: levels));
            }
        }
    }

    private static List<CanonicalUnmappedProperty> LevelStates(IReadOnlySet<string> metrics, BroadlinkReading reading)
    {
        var properties = new List<CanonicalUnmappedProperty>();
        AddLevel(BroadlinkKeys.Light, "Light", LightLevels, reading.LightLevel);
        AddLevel(BroadlinkKeys.AirQuality, "Air quality", AirQualityLevels, reading.AirQualityLevel);
        AddLevel(BroadlinkKeys.Noise, "Noise", NoiseLevels, reading.NoiseLevel);
        return properties;

        void AddLevel(string key, string name, string[] levels, int? level)
        {
            if (metrics.Contains(key))
            {
                properties.Add(new CanonicalUnmappedProperty(
                    key, UnmappedPropertyValueType.Enum, LevelName(key, level), name, AllowedValues: levels));
            }
        }
    }

    private static DiscoveredNumericFeature? Numeric(IReadOnlySet<string> metrics, string key, string name, string unit) =>
        metrics.Contains(key) ? new DiscoveredNumericFeature(key, name, IsControllable: false, Unit: unit) : null;

    private static double? Declared(IReadOnlySet<string> metrics, string key, double? value) =>
        metrics.Contains(key) ? value : null;
}
