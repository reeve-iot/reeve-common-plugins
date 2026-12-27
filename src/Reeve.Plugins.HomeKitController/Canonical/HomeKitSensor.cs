using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController.Canonical;

internal sealed class HomeKitSensor : HomeKitDevice
{
    public static readonly IReadOnlySet<string> ServiceTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        HapServiceType.TemperatureSensor, HapServiceType.HumiditySensor, HapServiceType.LightSensor,
        HapServiceType.MotionSensor, HapServiceType.ContactSensor, HapServiceType.OccupancySensor,
        HapServiceType.LeakSensor, HapServiceType.AirQualitySensor, HapServiceType.CarbonDioxideSensor,
    };

    private const string AirQualityKey = "homekit.airQuality";
    private static readonly string[] AirQualityNames = ["unknown", "excellent", "good", "fair", "inferior", "poor"];

    private readonly HapCharacteristic? temperature;
    private readonly HapCharacteristic? humidity;
    private readonly HapCharacteristic? illuminance;
    private readonly HapCharacteristic? motion;
    private readonly HapCharacteristic? contact;
    private readonly HapCharacteristic? occupancy;
    private readonly HapCharacteristic? leak;
    private readonly HapCharacteristic? co2;
    private readonly HapCharacteristic? pm25;
    private readonly HapCharacteristic? pm10;
    private readonly HapCharacteristic? voc;
    private readonly HapCharacteristic? airQuality;
    private readonly List<HapCharacteristic> tampered = [];

    public HomeKitSensor(HomeKitAccessoryContext accessory, HapAccessory source)
        : base(accessory, "sensor", accessory.Name)
    {
        temperature = First(source, HapServiceType.TemperatureSensor, HapCharacteristicType.CurrentTemperature);
        humidity = First(source, HapServiceType.HumiditySensor, HapCharacteristicType.CurrentRelativeHumidity);
        illuminance = First(source, HapServiceType.LightSensor, HapCharacteristicType.CurrentAmbientLightLevel);
        motion = First(source, HapServiceType.MotionSensor, HapCharacteristicType.MotionDetected);
        contact = First(source, HapServiceType.ContactSensor, HapCharacteristicType.ContactSensorState);
        occupancy = First(source, HapServiceType.OccupancySensor, HapCharacteristicType.OccupancyDetected);
        leak = First(source, HapServiceType.LeakSensor, HapCharacteristicType.LeakDetected);
        co2 = First(source, HapServiceType.CarbonDioxideSensor, HapCharacteristicType.CarbonDioxideLevel);
        pm25 = First(source, HapServiceType.AirQualitySensor, HapCharacteristicType.Pm25Density);
        pm10 = First(source, HapServiceType.AirQualitySensor, HapCharacteristicType.Pm10Density);
        voc = First(source, HapServiceType.AirQualitySensor, HapCharacteristicType.VocDensity);
        airQuality = First(source, HapServiceType.AirQualitySensor, HapCharacteristicType.AirQuality);

        foreach (var service in source.Services.Where(service => ServiceTypes.Contains(service.Type)))
        {
            WatchLowBattery(service);
            if (Watch(service, HapCharacteristicType.StatusTampered) is { Readable: true } tamper)
            {
                tampered.Add(tamper);
            }
        }
    }

    public override TypedDiscoveredDevice Describe(HapValues values) =>
        new DiscoveredSensorDevice(
            SourceId, Name, SourceTopic: null,
            Temperature: Reading(temperature, "temperature", "Temperature", "°C"),
            Humidity: Reading(humidity, "humidity", "Humidity", "%"),
            Illuminance: Reading(illuminance, "illuminance", "Illuminance", "lx"),
            MotionDetected: Flag(motion, "motion", "Motion"),
            BatteryLow: BatteryLowFeature(),
            BatteryLevel: BatteryLevelFeature(),
            UnmappedProperties: DescribeUnmapped(values),
            ContactOpen: Flag(contact, "contact_open", "Open"),
            Co2: Reading(co2, "co2", "Carbon dioxide", "ppm"),
            Voc: Reading(voc, "voc", "Volatile organic compounds", "µg/m³"),
            Pm25: Reading(pm25, "pm25", "PM2.5", "µg/m³"),
            Pm10: Reading(pm10, "pm10", "PM10", "µg/m³"),
            OccupancyDetected: Flag(occupancy, "occupancy", "Occupancy"),
            LeakDetected: Flag(leak, "leak", "Leak"),
            TamperDetected: tampered.Count > 0 ? new DiscoveredToggleFeature("tamper", "Tampered", IsControllable: false) : null);

    public override CanonicalDevice? BuildState(HapValues values, bool online, DateTimeOffset observedAt)
    {
        var builder = CanonicalDeviceBuilder.Sensor(Id, SourceId, Name).Online(online).LastUpdated(observedAt)
            .WithTemperature(values.Number(temperature))
            .WithHumidity(values.Number(humidity))
            .WithIlluminance(values.Number(illuminance))
            .WithMotionDetected(values.Bool(motion))
            .WithContactOpen(values.Bool(contact))
            .WithOccupancyDetected(values.Bool(occupancy))
            .WithLeakDetected(values.Bool(leak))
            .WithCo2(values.Number(co2))
            .WithPm25(values.Number(pm25))
            .WithPm10(values.Number(pm10))
            .WithVoc(values.Number(voc))
            .WithBattery(BatteryLevel(values), BatteryLow(values));

        if (tampered.Count > 0)
        {
            bool? any = null;
            foreach (var characteristic in tampered)
            {
                if (values.Bool(characteristic) is { } tamper)
                {
                    any = (any ?? false) || tamper;
                }
            }

            builder.WithTamperDetected(any);
        }

        var unmapped = InformationState(values);
        if (airQuality is { Readable: true })
        {
            unmapped.Add(new CanonicalUnmappedProperty(AirQualityKey, UnmappedPropertyValueType.Enum, AirQualityName(values),
                "Air quality", AirQualityNames));
        }

        return builder.AddUnmapped(unmapped).Build();
    }

    public override IReadOnlyList<HapWrite> Translate(DeviceCommand command) =>
        new CommandTranslation(command, Name).Complete();

    private List<DiscoveredUnmappedProperty> DescribeUnmapped(HapValues values)
    {
        var properties = DescribeInformation(values);
        if (airQuality is { Readable: true })
        {
            properties.Add(new DiscoveredUnmappedProperty(AirQualityKey, "Air quality", IsControllable: false, ValueType: "enum",
                CurrentValue: AirQualityName(values), AllowedValues: AirQualityNames,
                Description: "The accessory's own five-step grade, which is not an air quality index."));
        }

        return properties;
    }

    private string? AirQualityName(HapValues values) =>
        values.Int(airQuality) is { } grade and >= 0 && grade < AirQualityNames.Length
            ? AirQualityNames[grade]
            : null;

    private HapCharacteristic? First(HapAccessory source, string serviceType, string characteristicType) =>
        source.Find(serviceType) is { } service && Watch(service, characteristicType) is { Readable: true } characteristic
            ? characteristic
            : null;

    private static DiscoveredNumericFeature? Reading(HapCharacteristic? characteristic, string key, string name, string unit) =>
        characteristic is null ? null : new DiscoveredNumericFeature(key, name, IsControllable: false, Unit: unit);

    private static DiscoveredToggleFeature? Flag(HapCharacteristic? characteristic, string key, string name) =>
        characteristic is null ? null : new DiscoveredToggleFeature(key, name, IsControllable: false);
}
