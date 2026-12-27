using System.Globalization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController.Canonical;

internal abstract class HomeKitCoverBase : HomeKitDevice
{
    protected const string StateKey = "cover.state";
    protected const string PositionKey = "cover.position";
    protected const string TiltPercentKey = "cover.tiltPercent";
    private const string ObstructionKey = "homekit.obstructionDetected";

    private readonly HapCharacteristic? obstruction;

    protected HomeKitCoverBase(HomeKitAccessoryContext accessory, HapService service, string name)
        : base(accessory, service.Iid.ToString(CultureInfo.InvariantCulture), name)
    {
        obstruction = Watch(service, HapCharacteristicType.ObstructionDetected);
    }

    protected List<DiscoveredUnmappedProperty> DescribeUnmapped(HapValues values)
    {
        var properties = DescribeInformation(values);
        if (obstruction is { Readable: true })
        {
            properties.Add(BooleanDescriptor(ObstructionKey, "Obstruction detected", values.Bool(obstruction)));
        }

        return properties;
    }

    protected List<CanonicalUnmappedProperty> UnmappedState(HapValues values)
    {
        var properties = InformationState(values);
        if (obstruction is { Readable: true })
        {
            properties.Add(BooleanState(ObstructionKey, "Obstruction detected", values.Bool(obstruction)));
        }

        return properties;
    }
}

internal sealed class HomeKitWindowCovering : HomeKitCoverBase
{
    private const int Decreasing = 0;
    private const int Increasing = 1;

    private readonly HapCharacteristic? currentPosition;
    private readonly HapCharacteristic? targetPosition;
    private readonly HapCharacteristic? positionState;
    private readonly HapCharacteristic? hold;
    private readonly HapCharacteristic? currentTilt;
    private readonly HapCharacteristic? targetTilt;

    public HomeKitWindowCovering(HomeKitAccessoryContext accessory, HapService service, string name)
        : base(accessory, service, name)
    {
        currentPosition = Watch(service, HapCharacteristicType.CurrentPosition);
        targetPosition = Watch(service, HapCharacteristicType.TargetPosition);
        positionState = Watch(service, HapCharacteristicType.PositionState);
        hold = service.Find(HapCharacteristicType.HoldPosition);

        var vertical = service.Find(HapCharacteristicType.CurrentVerticalTiltAngle) is not null;
        currentTilt = Watch(service, vertical ? HapCharacteristicType.CurrentVerticalTiltAngle : HapCharacteristicType.CurrentHorizontalTiltAngle);
        targetTilt = Watch(service, vertical ? HapCharacteristicType.TargetVerticalTiltAngle : HapCharacteristicType.TargetHorizontalTiltAngle);
    }

    public override TypedDiscoveredDevice Describe(HapValues values) =>
        new DiscoveredCoverDevice(
            SourceId, Name, SourceTopic: null,
            Position: new DiscoveredNumericFeature("position", "Position", targetPosition is { Writable: true }, 0, 100, 1, "%"),
            StateControl: new DiscoveredEnumFeature("state", "State", targetPosition is { Writable: true },
                hold is { Writable: true }
                    ? [CoverStateTokens.Open, CoverStateTokens.Close, CoverStateTokens.Stop]
                    : [CoverStateTokens.Open, CoverStateTokens.Close]),
            Moving: positionState is null ? null : new DiscoveredToggleFeature("moving", "Moving", IsControllable: false),
            BatteryLow: BatteryLowFeature(),
            UnmappedProperties: DescribeUnmapped(values),
            TiltPercent: TiltRange(currentTilt) is null
                ? null
                : new DiscoveredNumericFeature("tilt", "Tilt", TiltRange(targetTilt) is not null && targetTilt!.Writable, 0, 100, 1, "%"));

    public override CanonicalDevice? BuildState(HapValues values, bool online, DateTimeOffset observedAt)
    {
        var position = values.Int(currentPosition) is { } raw ? Math.Clamp(raw, 0, 100) : (int?)null;
        var movement = values.Int(positionState);
        var state = movement switch
        {
            Decreasing => CoverStateTokens.Closing,
            Increasing => CoverStateTokens.Opening,
            _ => position switch
            {
                null => null,
                0 => CoverStateTokens.Close,
                _ => CoverStateTokens.Open,
            },
        };

        return new CoverDevice(Id, SourceId, Name, online, observedAt, position, state,
            Moving: movement is null ? null : movement is Decreasing or Increasing,
            BatteryLow: BatteryLow(values),
            UnmappedProperties: UnmappedState(values),
            TiltPercent: TiltPercent(values));
    }

    public override IReadOnlyList<HapWrite> Translate(DeviceCommand command)
    {
        var translation = new CommandTranslation(command, Name);
        switch (translation.Reader.GetToken(StateKey))
        {
            case CoverStateTokens.Open:
                translation.Add(StateKey, targetPosition, 100);
                break;
            case CoverStateTokens.Close:
                translation.Add(StateKey, targetPosition, 0);
                break;
            case CoverStateTokens.Stop:
                translation.Add(StateKey, hold, 1);
                break;
            case { } other:
                throw new NotSupportedException($"{Name} cannot be set to '{other}' for {StateKey}.");
        }

        translation.Number(PositionKey, targetPosition, percent => Math.Clamp(percent, 0, 100));
        if (translation.Reader.GetNumber(TiltPercentKey) is { } tilt)
        {
            if (TiltRange(targetTilt) is not var (min, max))
            {
                throw new NotSupportedException($"{Name} does not report a tilt range, so its tilt cannot be set.");
            }

            var percent = Math.Clamp(tilt, 0, 100);
            var angle = min == -90 && max == 0
                ? Math.Truncate((percent / 100 * (min - max)) + max)
                : Math.Truncate((percent / 100 * (max - min)) + min);
            translation.Add(TiltPercentKey, targetTilt, angle);
        }

        return translation.Complete();
    }

    private int? TiltPercent(HapValues values)
    {
        if (values.Number(currentTilt) is not { } angle || TiltRange(currentTilt) is not var (min, max))
        {
            return null;
        }

        var range = max - min;
        var percent = min == -90 && max == 0
            ? Math.Abs(Math.Truncate(100.0 / range * (angle - max)))
            : Math.Abs(Math.Truncate(100.0 / range * (angle - min)));
        return (int)Math.Clamp(percent, 0, 100);
    }

    private static (int Min, int Max)? TiltRange(HapCharacteristic? characteristic) =>
        characteristic is { MinValue: { } min, MaxValue: { } max } && (int)max - (int)min > 0 ? ((int)min, (int)max) : null;
}

internal sealed class HomeKitGarageDoor : HomeKitCoverBase
{
    private const int TargetOpen = 0;
    private const int TargetClosed = 1;

    private readonly HapCharacteristic? current;
    private readonly HapCharacteristic? target;

    public HomeKitGarageDoor(HomeKitAccessoryContext accessory, HapService service, string name)
        : base(accessory, service, name)
    {
        current = Watch(service, HapCharacteristicType.CurrentDoorState);
        target = Watch(service, HapCharacteristicType.TargetDoorState);
    }

    public override TypedDiscoveredDevice Describe(HapValues values) =>
        new DiscoveredCoverDevice(
            SourceId, Name, SourceTopic: null,
            Position: new DiscoveredNumericFeature("position", "Position", IsControllable: false, 0, 100, 1, "%"),
            StateControl: new DiscoveredEnumFeature("state", "State", target is { Writable: true },
                [CoverStateTokens.Open, CoverStateTokens.Close]),
            Moving: new DiscoveredToggleFeature("moving", "Moving", IsControllable: false),
            BatteryLow: BatteryLowFeature(),
            UnmappedProperties: DescribeUnmapped(values),
            DeviceClass: new DiscoveredEnumFeature("device_class", "Kind", IsControllable: false, [CoverDeviceClassTokens.Garage]));

    public override CanonicalDevice? BuildState(HapValues values, bool online, DateTimeOffset observedAt)
    {
        var state = values.Int(current) switch
        {
            0 => CoverStateTokens.Open,
            1 => CoverStateTokens.Close,
            2 => CoverStateTokens.Opening,
            3 => CoverStateTokens.Closing,
            4 => CoverStateTokens.Stop,
            _ => null,
        };

        return state is null
            ? null
            : new CoverDevice(Id, SourceId, Name, online, observedAt, Position: null, state,
                Moving: state is CoverStateTokens.Opening or CoverStateTokens.Closing,
                BatteryLow: BatteryLow(values),
                UnmappedProperties: UnmappedState(values),
                DeviceClass: CoverDeviceClassTokens.Garage);
    }

    public override IReadOnlyList<HapWrite> Translate(DeviceCommand command)
    {
        var translation = new CommandTranslation(command, Name);
        switch (translation.Reader.GetToken(StateKey))
        {
            case CoverStateTokens.Open:
                translation.Add(StateKey, target, TargetOpen);
                break;
            case CoverStateTokens.Close:
                translation.Add(StateKey, target, TargetClosed);
                break;
            case { } other:
                throw new NotSupportedException($"{Name} cannot be set to '{other}' for {StateKey}.");
        }

        return translation.Complete();
    }
}
