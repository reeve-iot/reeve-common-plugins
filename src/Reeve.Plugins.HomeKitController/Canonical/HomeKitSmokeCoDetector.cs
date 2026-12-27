using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController.Canonical;

internal sealed class HomeKitSmokeCoDetector : HomeKitDevice
{
    private readonly HapCharacteristic? smoke;
    private readonly HapCharacteristic? carbonMonoxide;
    private readonly HapCharacteristic? carbonMonoxideLevel;

    public HomeKitSmokeCoDetector(HomeKitAccessoryContext accessory, HapAccessory source)
        : base(accessory, "smoke", accessory.Name)
    {
        if (source.Find(HapServiceType.SmokeSensor) is { } smokeService)
        {
            smoke = Watch(smokeService, HapCharacteristicType.SmokeDetected);
            WatchLowBattery(smokeService);
        }

        if (source.Find(HapServiceType.CarbonMonoxideSensor) is { } coService)
        {
            carbonMonoxide = Watch(coService, HapCharacteristicType.CarbonMonoxideDetected);
            carbonMonoxideLevel = Watch(coService, HapCharacteristicType.CarbonMonoxideLevel);
            WatchLowBattery(coService);
        }
    }

    public override TypedDiscoveredDevice Describe(HapValues values) =>
        new DiscoveredSmokeCoDetectorDevice(
            SourceId, Name, SourceTopic: null,
            Smoke: smoke is null ? null : new DiscoveredToggleFeature("smoke", "Smoke", IsControllable: false),
            CarbonMonoxide: carbonMonoxide is null ? null : new DiscoveredToggleFeature("carbon_monoxide", "Carbon monoxide", IsControllable: false),
            CoPpm: carbonMonoxideLevel is null
                ? null
                : new DiscoveredNumericFeature("carbon_monoxide_level", "Carbon monoxide level", IsControllable: false, Unit: "ppm"),
            BatteryLevel: BatteryLevelFeature(),
            BatteryLow: BatteryLowFeature(),
            UnmappedProperties: DescribeInformation(values));

    public override CanonicalDevice? BuildState(HapValues values, bool online, DateTimeOffset observedAt) =>
        new SmokeCoDetectorDevice(
            Id, SourceId, Name, online, observedAt,
            SmokeDetected: values.Bool(smoke),
            CoDetected: values.Bool(carbonMonoxide),
            CoPpm: values.Number(carbonMonoxideLevel),
            BatteryLevel: BatteryLevel(values),
            BatteryLow: BatteryLow(values),
            UnmappedProperties: InformationState(values));

    public override IReadOnlyList<HapWrite> Translate(DeviceCommand command) =>
        new CommandTranslation(command, Name).Complete();
}
