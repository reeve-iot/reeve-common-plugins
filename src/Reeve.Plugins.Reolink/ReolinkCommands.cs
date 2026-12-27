using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.Reolink.Api;

namespace Reeve.Plugins.Reolink;

internal sealed record ReolinkTranslation(IReadOnlyList<ReolinkRequest> Requests, ReolinkChannel Expected, bool? Siren);

internal static class ReolinkCommands
{
    public static ReolinkTranslation ForCamera(ReolinkChannel channel, DeviceCommand command)
    {
        var requests = new List<ReolinkRequest>();
        var expected = channel;
        JsonObject? whiteLed = null;

        foreach (var value in command.Values)
        {
            switch (value.Key)
            {
                case ReolinkCanonical.NightVisionKey:
                    var dayNight = NightVision(Token(value));
                    var isp = Declared(channel.DayNight is null ? null : channel.Isp, value.Key).DeepClone().AsObject();
                    isp["dayNight"] = dayNight;
                    requests.Add(new ReolinkRequest("SetIsp", new JsonObject { ["Isp"] = isp }));
                    expected = expected with { DayNight = dayNight, Isp = isp };
                    break;

                case ReolinkCanonical.NightVisionIlluminationKey:
                    Declared(channel.InfraredLights, value.Key);
                    var infrared = Illumination(Token(value));
                    requests.Add(new ReolinkRequest("SetIrLights", new JsonObject
                    {
                        ["IrLights"] = new JsonObject { ["channel"] = channel.Index, ["state"] = infrared },
                    }));
                    expected = expected with { InfraredLights = infrared };
                    break;

                case ReolinkCanonical.LightKey:
                    Declared(channel.Floodlight, value.Key);
                    var on = Flag(value);
                    (whiteLed ??= new JsonObject { ["channel"] = channel.Index })["state"] = on ? 1 : 0;
                    expected = expected with { Floodlight = on };
                    break;

                case ReolinkCanonical.LightBrightnessKey:
                    Declared(channel.FloodlightBrightness, value.Key);
                    var brightness = (int)Math.Round(Math.Clamp(Number(value), 0, 100), MidpointRounding.AwayFromZero);
                    (whiteLed ??= new JsonObject { ["channel"] = channel.Index })["bright"] = brightness;
                    expected = expected with { FloodlightBrightness = brightness };
                    break;

                case ReolinkCanonical.StatusLightKey:
                    Declared(channel.HasStatusLed ? channel.StatusLed : null, value.Key);
                    var led = Flag(value) ? "On" : "Off";
                    requests.Add(new ReolinkRequest("SetPowerLed", new JsonObject
                    {
                        ["PowerLed"] = new JsonObject { ["channel"] = channel.Index, ["state"] = led },
                    }));
                    expected = expected with { StatusLed = led };
                    break;

                case ReolinkCanonical.ZoomKey:
                    var position = ReolinkCanonical.ZoomPosition(Declared(channel.ZoomRange, value.Key), Number(value));
                    requests.Add(new ReolinkRequest("StartZoomFocus", new JsonObject
                    {
                        ["ZoomFocus"] = new JsonObject { ["channel"] = channel.Index, ["op"] = "ZoomPos", ["pos"] = position },
                    }));
                    expected = expected with { ZoomPosition = position };
                    break;

                case ReolinkCanonical.PtzPresetKey:
                    var wanted = value.TextValue ?? value.TokenValue
                        ?? throw new ArgumentException($"{value.Key} needs the name of a preset, and the command carried none.");
                    var preset = Declared(channel.Presets, value.Key).FirstOrDefault(p => p.Name == wanted)
                        ?? throw new ArgumentException($"The camera has no preset named '{wanted}'.");
                    requests.Add(new ReolinkRequest("PtzCtrl", new JsonObject
                    {
                        ["channel"] = channel.Index, ["op"] = "ToPos", ["id"] = preset.Id,
                    }));
                    break;

                default:
                    throw new NotSupportedException($"A Reolink camera does not take {value.Key}.");
            }
        }

        if (whiteLed is not null)
        {
            requests.Add(new ReolinkRequest("SetWhiteLed", new JsonObject { ["WhiteLed"] = whiteLed }));
        }

        return new ReolinkTranslation(requests, expected, Siren: null);
    }

    public static ReolinkTranslation ForSiren(ReolinkChannel channel, DeviceCommand command)
    {
        if (!channel.HasSiren)
        {
            throw new NotSupportedException("This camera has no siren.");
        }

        if (command.Values is not [{ Key: ReolinkCanonical.SirenKey } value])
        {
            throw new NotSupportedException($"A Reolink siren takes {ReolinkCanonical.SirenKey} only.");
        }

        var on = Flag(value);
        return new ReolinkTranslation(
        [
            new ReolinkRequest("AudioAlarmPlay", new JsonObject
            {
                ["alarm_mode"] = "manul", ["manual_switch"] = on ? 1 : 0, ["channel"] = channel.Index,
            }),
        ], channel, on);
    }

    private static string NightVision(string token) => token switch
    {
        TriStateAutoTokens.Auto => "Auto",
        TriStateAutoTokens.Off => "Color",
        TriStateAutoTokens.On => "Black&White",
        _ => throw new ArgumentException($"Night vision is auto, off or on, not '{token}'."),
    };

    private static string Illumination(string token) => token switch
    {
        TriStateAutoTokens.Auto => "Auto",
        TriStateAutoTokens.Off => "Off",
        _ => throw new ArgumentException($"The infrared lights are auto or off, not '{token}'."),
    };

    private static T Declared<T>(T? feature, string key) where T : class =>
        feature ?? throw new NotSupportedException($"This camera does not offer {key}.");

    private static T Declared<T>(T? feature, string key) where T : struct =>
        feature ?? throw new NotSupportedException($"This camera does not offer {key}.");

    private static string Token(DeviceCommandValue value) =>
        value.TokenValue ?? value.TextValue
        ?? throw new ArgumentException($"{value.Key} needs a value, and the command carried none.");

    private static bool Flag(DeviceCommandValue value) =>
        value.BoolValue ?? throw new ArgumentException($"{value.Key} needs on or off, and the command carried neither.");

    private static double Number(DeviceCommandValue value) =>
        value.NumberValue ?? throw new ArgumentException($"{value.Key} needs a number, and the command carried none.");
}
