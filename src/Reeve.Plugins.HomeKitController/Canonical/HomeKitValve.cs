using System.Globalization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController.Canonical;

internal sealed class HomeKitValve : HomeKitDevice
{
    private const string IsOpenKey = "valve.isOpen";

    private readonly HapCharacteristic? active;
    private readonly HapCharacteristic? inUse;

    public HomeKitValve(HomeKitAccessoryContext accessory, HapService service, string name)
        : base(accessory, service.Iid.ToString(CultureInfo.InvariantCulture), name)
    {
        active = Watch(service, HapCharacteristicType.Active);
        inUse = Watch(service, HapCharacteristicType.InUse);
    }

    public override TypedDiscoveredDevice Describe(HapValues values) =>
        new DiscoveredValveDevice(
            SourceId, Name, SourceTopic: null,
            IsOpen: new DiscoveredToggleFeature("open", "Open", active is { Writable: true }),
            State: inUse is null
                ? null
                : new DiscoveredEnumFeature("state", "State", IsControllable: false,
                    [ValveStateTokens.Opening, ValveStateTokens.Closing, ValveStateTokens.Stopped]),
            BatteryLow: BatteryLowFeature(),
            UnmappedProperties: DescribeInformation(values));

    public override CanonicalDevice? BuildState(HapValues values, bool online, DateTimeOffset observedAt)
    {
        if (values.Bool(active) is not { } isActive)
        {
            return null;
        }

        var state = values.Bool(inUse) switch
        {
            null => null,
            { } flowing when flowing == isActive => ValveStateTokens.Stopped,
            _ => isActive ? ValveStateTokens.Opening : ValveStateTokens.Closing,
        };

        return new ValveDevice(Id, SourceId, Name, online, observedAt, isActive, state,
            BatteryLow: BatteryLow(values), UnmappedProperties: InformationState(values));
    }

    public override IReadOnlyList<HapWrite> Translate(DeviceCommand command)
    {
        var translation = new CommandTranslation(command, Name);
        translation.Toggle(IsOpenKey, active);
        return translation.Complete();
    }
}
