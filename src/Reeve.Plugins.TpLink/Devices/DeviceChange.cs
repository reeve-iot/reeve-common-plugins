using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.TpLink.Devices;

internal sealed record DeviceChange(
    IReadOnlyDictionary<int, bool> Sockets, bool? IsOn = null, int? Brightness = null, int? Kelvin = null, HueSaturation? Color = null)
{
    private const int KelvinTolerance = 50;
    private const int FullCircle = 360;

    private const string IsOnKey = "light.isOn";
    private const string BrightnessKey = "light.brightness";
    private const string ColorTemperatureKey = "light.colorTemperature";
    private const string ColorKey = "light.color";

    public static DeviceChange From(DeviceCommand command, DeviceReading current)
    {
        if (command.Values.Count == 0)
        {
            throw new ArgumentException($"The command for {current.Name} carries no value.");
        }

        return current.Light is { } light
            ? ForLight(command, light.Abilities, current.Name)
            : ForSockets(command, current);
    }

    public bool IsShownBy(DeviceReading reading) =>
        Sockets.All(wanted => reading.Sockets.Any(socket => socket.Number == wanted.Key && socket.IsOn == wanted.Value))
        && (IsOn is null || (reading.Light is { } light && light.IsOn == IsOn && ShowsShade(light)));

    private bool ShowsShade(LightReading light) =>
        (Brightness is null || light.Brightness == Brightness)
        && (Kelvin is null || (light.Kelvin is { } kelvin && Math.Abs(kelvin - Kelvin.Value) <= KelvinTolerance))
        && (Color is null || (light.Color is { } color && IsNear(color, Color)));

    private static bool IsNear(HueSaturation left, HueSaturation right)
    {
        var turn = Math.Abs(left.Hue - right.Hue) % FullCircle;
        return Math.Abs(left.Saturation - right.Saturation) <= 1
            && (Math.Min(turn, FullCircle - turn) <= 1 || (left.Saturation == 0 && right.Saturation == 0));
    }

    private static DeviceChange ForSockets(DeviceCommand command, DeviceReading current)
    {
        var root = current.Kind == DeviceKind.Switch ? "switch" : "outlet";
        var wanted = new Dictionary<int, bool>();
        foreach (var value in command.Values)
        {
            if (!CanonicalPropertyKey.TryParse(value.Key, out var path, out var number, out _)
                || path != root
                || value.BoolValue is not { } isOn
                || current.Sockets.All(socket => socket.Number != number))
            {
                throw NotAccepted(current.Name, value);
            }

            wanted[number] = isOn;
        }

        return new DeviceChange(wanted);
    }

    private static DeviceChange ForLight(DeviceCommand command, LightAbilities abilities, string name)
    {
        bool? isOn = null;
        int? brightness = null;
        int? kelvin = null;
        HueSaturation? color = null;

        foreach (var value in command.Values)
        {
            switch (value.Key)
            {
                case IsOnKey when value.BoolValue is { } requested:
                    isOn = requested;
                    break;
                case BrightnessKey when abilities.Dims && Finite(value) is { } percent:
                    brightness = (int)Math.Clamp(Math.Round(percent), 1, 100);
                    break;
                case ColorTemperatureKey when abilities.Kelvins is { } range && Finite(value) is { } wanted:
                    kelvin = (int)Math.Clamp(Math.Round(wanted), range.Min, range.Max);
                    break;
                case ColorKey when abilities.Colours && value.ColorValue is { } requested:
                    color = Wire(requested);
                    break;
                default:
                    throw NotAccepted(name, value);
            }
        }

        if (kelvin is not null && color is not null)
        {
            throw new ArgumentException($"The command for {name} asks for a colour and a colour temperature at once; the lamp shows only one of them.");
        }

        return isOn == false
            ? new DeviceChange(NoSockets, false)
            : new DeviceChange(NoSockets, true, brightness, kelvin, color);
    }

    private static readonly Dictionary<int, bool> NoSockets = [];

    private static double? Finite(DeviceCommandValue value) =>
        value.NumberValue is { } number && double.IsFinite(number) ? number : null;

    private static HueSaturation Wire(ColorValue color)
    {
        var (hue, saturation) = color is { Hue: { } h, Saturation: { } s } && double.IsFinite(h) && double.IsFinite(s)
            ? (h, s)
            : ColorSpace.ToHueSaturation(color.Red, color.Green, color.Blue);
        var turned = ((int)Math.Round(hue % FullCircle) + FullCircle) % FullCircle;
        return new HueSaturation(turned, (int)Math.Clamp(Math.Round(saturation), 0, 100));
    }

    private static NotSupportedException NotAccepted(string name, DeviceCommandValue value) =>
        new($"{name} does not accept a command for {value.Key} with this value.");
}
