using System.Security.Cryptography;
using System.Text;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController.Canonical;

internal sealed class HapValues(IReadOnlyDictionary<HapCharacteristicId, HapValue> values)
{
    public double? Number(HapCharacteristic? characteristic) => Find(characteristic)?.AsNumber();

    public int? Int(HapCharacteristic? characteristic) => Find(characteristic)?.AsInt();

    public bool? Bool(HapCharacteristic? characteristic) => Find(characteristic)?.AsBool();

    public string? Text(HapCharacteristic? characteristic) =>
        Find(characteristic) is { Kind: HapValueKind.Text, Text: { Length: > 0 } text } ? text : null;

    private HapValue? Find(HapCharacteristic? characteristic) =>
        characteristic is not null && values.TryGetValue(characteristic.Id, out var value) ? value : null;
}

internal sealed record HomeKitAccessoryContext(string SourcePrefix, long Aid, string Name, HapService? Information, HapService? Battery);

internal abstract class HomeKitDevice
{
    private const string ManufacturerKey = "homekit.manufacturer";
    private const string ModelKey = "homekit.model";
    private const string FirmwareKey = "homekit.firmwareRevision";

    private readonly List<HapCharacteristic> watched = [];
    private readonly HapCharacteristic? manufacturer;
    private readonly HapCharacteristic? model;
    private readonly HapCharacteristic? firmware;
    private readonly HapCharacteristic? batteryLevel;
    private readonly List<HapCharacteristic> lowBattery = [];

    protected HomeKitDevice(HomeKitAccessoryContext accessory, string suffix, string name)
    {
        SourceId = $"{accessory.SourcePrefix}:{accessory.Aid}:{suffix}";
        Name = name;
        Id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(SourceId)).AsSpan(0, 16));

        if (accessory.Information is { } information)
        {
            manufacturer = Watch(information, HapCharacteristicType.Manufacturer);
            model = Watch(information, HapCharacteristicType.Model);
            firmware = Watch(information, HapCharacteristicType.FirmwareRevision);
        }

        if (accessory.Battery is { } battery)
        {
            batteryLevel = Watch(battery, HapCharacteristicType.BatteryLevel);
            WatchLowBattery(battery);
        }
    }

    public string SourceId { get; }

    public string Name { get; }

    public Guid Id { get; }

    public IReadOnlyList<HapCharacteristic> Watched => watched;

    public abstract TypedDiscoveredDevice Describe(HapValues values);

    public abstract CanonicalDevice? BuildState(HapValues values, bool online, DateTimeOffset observedAt);

    public abstract IReadOnlyList<HapWrite> Translate(DeviceCommand command);

    protected bool HasBatteryLevel => batteryLevel is not null;

    protected bool HasLowBattery => lowBattery.Count > 0;

    protected HapCharacteristic? Watch(HapService service, string type)
    {
        var characteristic = service.Find(type);
        if (characteristic is { Readable: true } && !watched.Contains(characteristic))
        {
            watched.Add(characteristic);
        }

        return characteristic;
    }

    protected void WatchLowBattery(HapService service)
    {
        if (Watch(service, HapCharacteristicType.StatusLowBattery) is { Readable: true } characteristic)
        {
            lowBattery.Add(characteristic);
        }
    }

    protected double? BatteryLevel(HapValues values) =>
        values.Number(batteryLevel) is { } level ? Math.Clamp(level, 0, 100) : null;

    protected bool? BatteryLow(HapValues values)
    {
        bool? result = null;
        foreach (var characteristic in lowBattery)
        {
            if (values.Bool(characteristic) is { } low)
            {
                result = (result ?? false) || low;
            }
        }

        return result;
    }

    protected DiscoveredNumericFeature? BatteryLevelFeature() =>
        HasBatteryLevel ? new DiscoveredNumericFeature("battery_level", "Battery", IsControllable: false, 0, 100, Unit: "%") : null;

    protected DiscoveredToggleFeature? BatteryLowFeature() =>
        HasLowBattery ? new DiscoveredToggleFeature("battery_low", "Battery low", IsControllable: false) : null;

    protected List<DiscoveredUnmappedProperty> DescribeInformation(HapValues values)
    {
        var properties = new List<DiscoveredUnmappedProperty>();
        AddDescriptor(properties, ManufacturerKey, "Manufacturer", manufacturer, values);
        AddDescriptor(properties, ModelKey, "Model", model, values);
        AddDescriptor(properties, FirmwareKey, "Firmware", firmware, values);
        return properties;
    }

    protected List<CanonicalUnmappedProperty> InformationState(HapValues values)
    {
        var properties = new List<CanonicalUnmappedProperty>();
        AddState(properties, ManufacturerKey, "Manufacturer", manufacturer, values);
        AddState(properties, ModelKey, "Model", model, values);
        AddState(properties, FirmwareKey, "Firmware", firmware, values);
        return properties;
    }

    protected static DiscoveredUnmappedProperty BooleanDescriptor(string key, string name, bool? value) =>
        new(key, name, IsControllable: false, ValueType: "boolean", CurrentValue: value?.ToString());

    protected static CanonicalUnmappedProperty BooleanState(string key, string name, bool? value) =>
        new(key, UnmappedPropertyValueType.Boolean, value?.ToString(), name);

    private static void AddDescriptor(
        List<DiscoveredUnmappedProperty> properties, string key, string name, HapCharacteristic? characteristic, HapValues values)
    {
        if (characteristic is { Readable: true })
        {
            properties.Add(new DiscoveredUnmappedProperty(key, name, IsControllable: false, ValueType: "string",
                CurrentValue: values.Text(characteristic)));
        }
    }

    private static void AddState(
        List<CanonicalUnmappedProperty> properties, string key, string name, HapCharacteristic? characteristic, HapValues values)
    {
        if (characteristic is { Readable: true })
        {
            properties.Add(new CanonicalUnmappedProperty(key, UnmappedPropertyValueType.String, values.Text(characteristic), name));
        }
    }
}
