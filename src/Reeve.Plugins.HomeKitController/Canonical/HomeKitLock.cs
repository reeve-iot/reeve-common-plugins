using System.Globalization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController.Canonical;

internal sealed class HomeKitLock : HomeKitDevice
{
    private const string LockStateKey = "lock.lockState";
    private const int Unsecured = 0;
    private const int Secured = 1;

    private static readonly Dictionary<string, int> TargetWire = new(StringComparer.Ordinal)
    {
        [LockStateTokens.Unlocked] = Unsecured,
        [LockStateTokens.Locked] = Secured,
    };

    private readonly HapCharacteristic? current;
    private readonly HapCharacteristic? target;

    public HomeKitLock(HomeKitAccessoryContext accessory, HapService service, string name)
        : base(accessory, service.Iid.ToString(CultureInfo.InvariantCulture), name)
    {
        current = Watch(service, HapCharacteristicType.LockCurrentState);
        target = Watch(service, HapCharacteristicType.LockTargetState);
    }

    public override TypedDiscoveredDevice Describe(HapValues values) =>
        new DiscoveredLockDevice(
            SourceId, Name, SourceTopic: null,
            LockState: new DiscoveredEnumFeature("lock_state", "Lock", target is { Writable: true },
                [LockStateTokens.Locked, LockStateTokens.Unlocked]),
            BatteryLevel: BatteryLevelFeature(),
            BatteryLow: BatteryLowFeature(),
            UnmappedProperties: DescribeInformation(values));

    public override CanonicalDevice? BuildState(HapValues values, bool online, DateTimeOffset observedAt)
    {
        var currentState = values.Int(current);
        var targetState = values.Int(target);
        var token = (currentState, targetState) switch
        {
            (Unsecured, Secured) => LockStateTokens.Locking,
            (Secured, Unsecured) => LockStateTokens.Unlocking,
            (Unsecured, _) => LockStateTokens.Unlocked,
            (Secured, _) => LockStateTokens.Locked,
            (2, _) => LockStateTokens.Jammed,
            (3, _) => LockStateTokens.Unknown,
            _ => null,
        };

        return token is null
            ? null
            : new LockDevice(Id, SourceId, Name, online, observedAt, token,
                BatteryLevel: BatteryLevel(values), BatteryLow: BatteryLow(values), UnmappedProperties: InformationState(values));
    }

    public override IReadOnlyList<HapWrite> Translate(DeviceCommand command)
    {
        var translation = new CommandTranslation(command, Name);
        translation.Token(LockStateKey, target, TargetWire);
        return translation.Complete();
    }
}
