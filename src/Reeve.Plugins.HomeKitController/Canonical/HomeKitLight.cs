using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using Reeve.PluginAuthoring.Units;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.HomeKitController.Canonical;

internal sealed class HomeKitLight : HomeKitDevice
{
    private const string IsOnKey = "light.isOn";
    private const string BrightnessKey = "light.brightness";
    private const string ColorTemperatureKey = "light.colorTemperature";
    private const string ColorKey = "light.color";
    private const int MinKelvin = 1000;
    private const int MaxKelvin = 12000;

    private readonly HapCharacteristic? on;
    private readonly HapCharacteristic? brightness;
    private readonly HapCharacteristic? colorTemperature;
    private readonly HapCharacteristic? hue;
    private readonly HapCharacteristic? saturation;

    public HomeKitLight(HomeKitAccessoryContext accessory, HapService service, string name)
        : base(accessory, service.Iid.ToString(System.Globalization.CultureInfo.InvariantCulture), name)
    {
        on = Watch(service, HapCharacteristicType.On);
        brightness = Watch(service, HapCharacteristicType.Brightness);
        colorTemperature = Watch(service, HapCharacteristicType.ColorTemperature);
        hue = Watch(service, HapCharacteristicType.Hue);
        saturation = Watch(service, HapCharacteristicType.Saturation);
    }

    private bool HasColor => hue is not null && saturation is not null;

    public override TypedDiscoveredDevice Describe(HapValues values) =>
        new DiscoveredLightDevice(
            SourceId, Name, SourceTopic: null,
            State: new DiscoveredToggleFeature("on", "Power", on is { Writable: true }),
            Brightness: brightness is null
                ? null
                : new DiscoveredNumericFeature("brightness", "Brightness", brightness.Writable, 0, 100, 1, "%"),
            ColorTemperature: colorTemperature is null
                ? null
                : new DiscoveredNumericFeature("color_temperature", "Color temperature", colorTemperature.Writable,
                    Kelvin(colorTemperature.MaxValue) ?? MinKelvin, Kelvin(colorTemperature.MinValue) ?? MaxKelvin, Unit: "K"),
            Color: HasColor
                ? new DiscoveredColorFeature("red", "green", "blue", "Color", hue!.Writable && saturation!.Writable)
                : null,
            UnmappedProperties: DescribeInformation(values));

    public override CanonicalDevice? BuildState(HapValues values, bool online, DateTimeOffset observedAt)
    {
        if (values.Bool(on) is not { } isOn)
        {
            return null;
        }

        var builder = CanonicalDeviceBuilder.Light(Id, SourceId, Name).Online(online).LastUpdated(observedAt).IsOn(isOn);
        if (values.Number(brightness) is { } level)
        {
            builder.WithBrightnessPercent((int)Math.Round(Math.Clamp(level, 0, 100)));
        }

        if (values.Number(colorTemperature) is { } mireds and > 0)
        {
            builder.WithColorTemperatureKelvin(Kelvin(mireds));
        }

        if (values.Number(hue) is { } hueDegrees && values.Number(saturation) is { } saturationPercent)
        {
            var (red, green, blue) = ColorSpace.FromHueSaturation(hueDegrees, saturationPercent);
            builder.WithColor(new ColorValue(red, green, blue, ColorModel.HueSaturation, hueDegrees, saturationPercent));
        }

        return builder.AddUnmapped(InformationState(values)).Build();
    }

    public override IReadOnlyList<HapWrite> Translate(DeviceCommand command)
    {
        var translation = new CommandTranslation(command, Name);
        var power = translation.Reader.GetToggle(IsOnKey);
        var level = translation.Reader.GetNumber(BrightnessKey);
        translation.Toggle(IsOnKey, on);
        var switchesOff = power is null && level <= 0 && brightness is { Writable: true } && on is { Writable: true };
        if (switchesOff)
        {
            translation.Add(BrightnessKey, on, 0);
        }
        else
        {
            translation.Number(BrightnessKey, brightness, percent => Math.Clamp(percent, 1, 100));
        }

        translation.Number(ColorTemperatureKey, colorTemperature, kelvin => UnitConverters.KelvinToMireds(kelvin));
        if (translation.Reader.GetColor(ColorKey) is { } color)
        {
            var (hueDegrees, saturationPercent) = color is { Hue: { } h, Saturation: { } s }
                ? (h, s)
                : ColorSpace.ToHueSaturation(color.Red, color.Green, color.Blue);
            translation.Add(ColorKey, hue, hueDegrees);
            translation.Add(ColorKey, saturation, saturationPercent);
        }

        var writes = translation.Complete();
        return power is null && !switchesOff && writes.Count > 0 && on is { Writable: true }
            ? [new HapWrite(on.Id, on.ToWire(1)), .. writes]
            : writes;
    }

    private static int? Kelvin(double? mireds) =>
        mireds is { } value and > 0 ? Math.Clamp(UnitConverters.MiredsToKelvin(value), MinKelvin, MaxKelvin) : null;
}
