using System.Globalization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController.Canonical;

internal sealed class HomeKitSecuritySystem : HomeKitDevice
{
    private const string StateKey = "alarmcontrolpanel.state";

    private static readonly (int Wire, string Token)[] Targets =
    [
        (0, AlarmControlPanelStateTokens.ArmedHome),
        (1, AlarmControlPanelStateTokens.ArmedAway),
        (2, AlarmControlPanelStateTokens.ArmedNight),
        (3, AlarmControlPanelStateTokens.Disarmed),
    ];

    private static readonly Dictionary<string, int> TargetWire = Targets.ToDictionary(target => target.Token, target => target.Wire);

    private readonly HapCharacteristic? current;
    private readonly HapCharacteristic? target;

    public HomeKitSecuritySystem(HomeKitAccessoryContext accessory, HapService service, string name)
        : base(accessory, service.Iid.ToString(CultureInfo.InvariantCulture), name)
    {
        current = Watch(service, HapCharacteristicType.SecuritySystemCurrentState);
        target = Watch(service, HapCharacteristicType.SecuritySystemTargetState);
    }

    public override TypedDiscoveredDevice Describe(HapValues values) =>
        new DiscoveredAlarmControlPanelDevice(
            SourceId, Name, SourceTopic: null,
            State: new DiscoveredEnumFeature("state", "State", target is { Writable: true },
                Targets.Where(entry => target is null || target.Allows(entry.Wire)).Select(entry => entry.Token).ToList()),
            BatteryLow: BatteryLowFeature(),
            UnmappedProperties: DescribeInformation(values));

    public override CanonicalDevice? BuildState(HapValues values, bool online, DateTimeOffset observedAt)
    {
        var token = values.Int(current) switch
        {
            0 => AlarmControlPanelStateTokens.ArmedHome,
            1 => AlarmControlPanelStateTokens.ArmedAway,
            2 => AlarmControlPanelStateTokens.ArmedNight,
            3 => AlarmControlPanelStateTokens.Disarmed,
            4 => AlarmControlPanelStateTokens.Triggered,
            _ => null,
        };

        return token is null
            ? null
            : new AlarmControlPanelDevice(Id, SourceId, Name, online, observedAt, token,
                BatteryLow: BatteryLow(values), UnmappedProperties: InformationState(values));
    }

    public override IReadOnlyList<HapWrite> Translate(DeviceCommand command)
    {
        var translation = new CommandTranslation(command, Name);
        translation.Token(StateKey, target, TargetWire);
        return translation.Complete();
    }
}
