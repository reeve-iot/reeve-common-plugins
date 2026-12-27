using System.Security.Cryptography;
using System.Text;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.TpLink.Devices;

internal sealed class TpLinkMapper(string sourceId)
{
    private readonly Guid id = new(SHA256.HashData(Encoding.UTF8.GetBytes(sourceId)).AsSpan(0, 16));
    private bool hasPower;
    private bool hasVoltage;
    private bool hasCurrent;
    private bool hasEnergy;

    public (TypedDiscoveredDevice Device, string Signature) Describe(DeviceReading reading)
    {
        if (reading.Light is { } light)
        {
            return (DescribeLight(reading, light.Abilities), $"light|{reading.Name}|{light.Abilities}");
        }

        hasPower |= reading.Meter?.Watts is not null;
        hasVoltage |= reading.Meter?.Volts is not null;
        hasCurrent |= reading.Meter?.Amperes is not null;
        hasEnergy |= reading.Meter?.WattHours is not null;
        var channels = reading.Sockets
            .Select(socket => new DiscoveredSwitchChannel(socket.Number, socket.Name, $"channel{socket.Number}", IsControllable: true))
            .ToList();
        TypedDiscoveredDevice device = reading.Kind == DeviceKind.Switch
            ? new DiscoveredSwitchDevice(sourceId, reading.Name, null, channels)
            : new DiscoveredOutletDevice(
                sourceId, reading.Name, null, channels,
                PowerWatts: hasPower ? new DiscoveredNumericFeature("power", "Power", false, Unit: "W") : null,
                VoltageVolts: hasVoltage ? new DiscoveredNumericFeature("voltage", "Voltage", false, Unit: "V") : null,
                CurrentAmperes: hasCurrent ? new DiscoveredNumericFeature("current", "Current", false, Unit: "A") : null,
                EnergyKWh: hasEnergy ? new DiscoveredNumericFeature("energy", "Energy", false, Unit: "Wh") : null);
        var names = string.Join(',', reading.Sockets.Select(socket => $"{socket.Number}={socket.Name}"));
        return (device, $"{reading.Kind}|{reading.Name}|{names}|{hasPower}|{hasVoltage}|{hasCurrent}|{hasEnergy}");
    }

    public CanonicalDevice State(DeviceReading reading, DateTimeOffset observedAt) => reading.Light is { } light
        ? new LightDevice(
            id, sourceId, reading.Name, true, observedAt, light.IsOn,
            Brightness: light.Abilities.Dims && light.Brightness is >= 0 and <= 100 ? light.Brightness : null,
            ColorTemperature: light.Kelvin,
            Color: light.Color is { } color ? ToColor(color) : null)
        : reading.Kind == DeviceKind.Switch
            ? new SwitchDevice(
                id, sourceId, reading.Name, true, observedAt,
                [.. reading.Sockets.Select(socket => new SwitchChannel(socket.Number, socket.IsOn, socket.Name))])
            : new OutletDevice(
                id, sourceId, reading.Name, true, observedAt,
                [.. reading.Sockets.Select(socket => new OutletChannel(socket.Number, socket.IsOn, ToSpec(socket.Meter), socket.Name))],
                ToSpec(reading.Meter));

    private DiscoveredLightDevice DescribeLight(DeviceReading reading, LightAbilities abilities) =>
        new(
            sourceId, reading.Name, null,
            new DiscoveredToggleFeature("isOn", "State", IsControllable: true),
            Brightness: abilities.Dims ? new DiscoveredNumericFeature("brightness", "Brightness", true, 1, 100, 1, "%") : null,
            ColorTemperature: abilities.Kelvins is { } range
                ? new DiscoveredNumericFeature("colorTemperature", "Color temperature", true, range.Min, range.Max, 1, "K")
                : null,
            Color: abilities.Colours ? new DiscoveredColorFeature("red", "green", "blue", "Color", IsControllable: true) : null);

    private static PowerSpec? ToSpec(MeterReading? meter) =>
        meter is null || meter == new MeterReading(null, null, null, null)
            ? null
            : new PowerSpec(meter.Watts, meter.WattHours, meter.Volts, meter.Amperes);

    private static ColorValue ToColor(HueSaturation color)
    {
        var (red, green, blue) = ColorSpace.FromHueSaturation(color.Hue, color.Saturation);
        return new ColorValue(red, green, blue, ColorModel.HueSaturation, color.Hue, color.Saturation);
    }
}
