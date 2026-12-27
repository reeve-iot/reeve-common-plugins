using System.Globalization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController.Canonical;

internal sealed class HomeKitFan : HomeKitDevice
{
    private const string IsOnKey = "fan.isOn";
    private const string PercentKey = "fan.percent";
    private const string OscillatingKey = "fan.oscillating";
    private const string DirectionKey = "fan.direction";

    private static readonly Dictionary<string, int> DirectionWire = new(StringComparer.Ordinal)
    {
        [FanDirectionTokens.Forward] = 0,
        [FanDirectionTokens.Reverse] = 1,
    };

    private readonly HapCharacteristic? power;
    private readonly HapCharacteristic? speed;
    private readonly HapCharacteristic? swing;
    private readonly HapCharacteristic? direction;

    public HomeKitFan(HomeKitAccessoryContext accessory, HapService service, string name)
        : base(accessory, service.Iid.ToString(CultureInfo.InvariantCulture), name)
    {
        power = Watch(service, service.Type == HapServiceType.FanV2 ? HapCharacteristicType.Active : HapCharacteristicType.On);
        speed = Watch(service, HapCharacteristicType.RotationSpeed);
        swing = Watch(service, HapCharacteristicType.SwingMode);
        direction = Watch(service, HapCharacteristicType.RotationDirection);
    }

    private (double Low, double High) SpeedRange =>
        (Math.Round(speed?.MinValue ?? 0) + 1, Math.Round(speed?.MaxValue ?? 100));

    public override TypedDiscoveredDevice Describe(HapValues values) =>
        new DiscoveredFanDevice(
            SourceId, Name, SourceTopic: null,
            State: new DiscoveredToggleFeature("on", "Power", power is { Writable: true }),
            Oscillating: swing is null ? null : new DiscoveredToggleFeature("oscillating", "Oscillating", swing.Writable),
            BatteryLow: BatteryLowFeature(),
            UnmappedProperties: DescribeInformation(values),
            SpeedPercent: speed is null ? null : new DiscoveredNumericFeature("percent", "Speed", speed.Writable, 0, 100, 1, "%"),
            Direction: direction is null
                ? null
                : new DiscoveredEnumFeature("direction", "Direction", direction.Writable,
                    [FanDirectionTokens.Forward, FanDirectionTokens.Reverse]));

    public override CanonicalDevice? BuildState(HapValues values, bool online, DateTimeOffset observedAt)
    {
        if (values.Bool(power) is not { } isOn)
        {
            return null;
        }

        int? percent = null;
        if (values.Number(speed) is { } rotation)
        {
            var (low, high) = SpeedRange;
            percent = (int)Math.Clamp(Math.Floor((rotation - (low - 1)) * 100 / (high - low + 1)), 0, 100);
        }

        return new FanDevice(Id, SourceId, Name, online, observedAt, isOn,
            Oscillating: values.Bool(swing),
            BatteryLow: BatteryLow(values),
            UnmappedProperties: InformationState(values),
            Percent: percent,
            Direction: values.Int(direction) switch
            {
                0 => FanDirectionTokens.Forward,
                1 => FanDirectionTokens.Reverse,
                _ => null,
            });
    }

    public override IReadOnlyList<HapWrite> Translate(DeviceCommand command)
    {
        var translation = new CommandTranslation(command, Name);
        translation.Toggle(IsOnKey, power);
        if (translation.Reader.GetNumber(PercentKey) is { } percent)
        {
            percent = Math.Clamp(percent, 0, 100);
            if (percent == 0)
            {
                translation.Add(PercentKey, power, 0);
            }
            else
            {
                var (low, high) = SpeedRange;
                translation.Add(PercentKey, speed, Math.Round(((high - low + 1) * percent / 100) + (low - 1)));
            }
        }

        translation.Toggle(OscillatingKey, swing);
        translation.Token(DirectionKey, direction, DirectionWire);
        return translation.Complete();
    }
}
