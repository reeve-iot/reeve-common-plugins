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
        var whiteLed = new JsonObject { ["channel"] = channel.Index };

        foreach (var value in command.Values)
        {
            expected = value.Key switch
            {
                ReolinkCanonical.NightVisionKey => NightVision(expected, value, requests),
                ReolinkCanonical.NightVisionIlluminationKey => Illumination(expected, value, requests),
                ReolinkCanonical.LightKey => Light(expected, value, whiteLed),
                ReolinkCanonical.LightBrightnessKey => LightBrightness(expected, value, whiteLed),
                ReolinkCanonical.StatusLightKey => StatusLight(expected, value, requests),
                ReolinkCanonical.ZoomKey => Zoom(expected, value, requests),
                ReolinkCanonical.PtzPresetKey => Preset(expected, value, requests),
                _ => throw new NotSupportedException($"A Reolink camera does not take {value.Key}."),
            };
        }

        if (whiteLed.Count > 1)
        {
            requests.Add(new ReolinkRequest("SetWhiteLed", new JsonObject { ["WhiteLed"] = whiteLed }));
        }

        return new ReolinkTranslation(requests, expected, Siren: null);
    }

    private static ReolinkChannel NightVision(ReolinkChannel channel, DeviceCommandValue value, List<ReolinkRequest> requests)
    {
        Declared(channel.DayNight, value.Key);
        var dayNight = NightVisionMode(Token(value));
        var isp = Declared(channel.Isp, value.Key).DeepClone().AsObject();
        isp["dayNight"] = dayNight;
        requests.Add(new ReolinkRequest("SetIsp", new JsonObject { ["Isp"] = isp }));
        return channel with { DayNight = dayNight, Isp = isp };
    }

    private static ReolinkChannel Illumination(ReolinkChannel channel, DeviceCommandValue value, List<ReolinkRequest> requests)
    {
        Declared(channel.InfraredLights, value.Key);
        var infrared = InfraredState(Token(value));
        requests.Add(new ReolinkRequest("SetIrLights", new JsonObject
        {
            ["IrLights"] = new JsonObject { ["channel"] = channel.Index, ["state"] = infrared },
        }));
        return channel with { InfraredLights = infrared };
    }

    private static ReolinkChannel Light(ReolinkChannel channel, DeviceCommandValue value, JsonObject whiteLed)
    {
        Declared(channel.Floodlight is not null, value.Key);
        var on = Flag(value);
        whiteLed["state"] = Convert.ToInt32(on);
        return channel with { Floodlight = on };
    }

    private static ReolinkChannel LightBrightness(ReolinkChannel channel, DeviceCommandValue value, JsonObject whiteLed)
    {
        Declared(channel.FloodlightBrightness is not null, value.Key);
        var brightness = (int)Math.Round(Math.Clamp(Number(value), 0, 100), MidpointRounding.AwayFromZero);
        whiteLed["bright"] = brightness;
        return channel with { FloodlightBrightness = brightness };
    }

    private static ReolinkChannel StatusLight(ReolinkChannel channel, DeviceCommandValue value, List<ReolinkRequest> requests)
    {
        Declared(channel.StatusLed, value.Key);
        var led = Flag(value) ? "On" : "Off";
        requests.Add(new ReolinkRequest("SetPowerLed", new JsonObject
        {
            ["PowerLed"] = new JsonObject { ["channel"] = channel.Index, ["state"] = led },
        }));
        return channel with { StatusLed = led };
    }

    private static ReolinkChannel Zoom(ReolinkChannel channel, DeviceCommandValue value, List<ReolinkRequest> requests)
    {
        var position = ReolinkCanonical.ZoomPosition(Declared(channel.ZoomRange, value.Key), Number(value));
        requests.Add(new ReolinkRequest("StartZoomFocus", new JsonObject
        {
            ["ZoomFocus"] = new JsonObject { ["channel"] = channel.Index, ["op"] = "ZoomPos", ["pos"] = position },
        }));
        return channel with { ZoomPosition = position };
    }

    private static ReolinkChannel Preset(ReolinkChannel channel, DeviceCommandValue value, List<ReolinkRequest> requests)
    {
        var wanted = value.TextValue ?? value.TokenValue
            ?? throw new ArgumentException($"{value.Key} needs the name of a preset, and the command carried none.");
        var preset = Declared(channel.Presets, value.Key).FirstOrDefault(p => p.Name == wanted)
            ?? throw new ArgumentException($"The camera has no preset named '{wanted}'.");
        requests.Add(new ReolinkRequest("PtzCtrl", new JsonObject
        {
            ["channel"] = channel.Index, ["op"] = "ToPos", ["id"] = preset.Id,
        }));
        return channel;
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
                ["alarm_mode"] = "manul", ["manual_switch"] = Convert.ToInt32(on), ["channel"] = channel.Index,
            }),
        ], channel, on);
    }

    private static string NightVisionMode(string token) => token switch
    {
        TriStateAutoTokens.Auto => "Auto",
        TriStateAutoTokens.Off => "Color",
        TriStateAutoTokens.On => "Black&White",
        _ => throw new ArgumentException($"Night vision is auto, off or on, not '{token}'."),
    };

    private static string InfraredState(string token) => token switch
    {
        TriStateAutoTokens.Auto => "Auto",
        TriStateAutoTokens.Off => "Off",
        _ => throw new ArgumentException($"The infrared lights are auto or off, not '{token}'."),
    };

    private static T Declared<T>(T? feature, string key) where T : class =>
        feature ?? throw new NotSupportedException($"This camera does not offer {key}.");

    private static void Declared(bool offered, string key)
    {
        if (!offered)
        {
            throw new NotSupportedException($"This camera does not offer {key}.");
        }
    }

    private static string Token(DeviceCommandValue value) =>
        value.TokenValue ?? value.TextValue
        ?? throw new ArgumentException($"{value.Key} needs a value, and the command carried none.");

    private static bool Flag(DeviceCommandValue value) =>
        value.BoolValue ?? throw new ArgumentException($"{value.Key} needs on or off, and the command carried neither.");

    private static double Number(DeviceCommandValue value) =>
        value.NumberValue ?? throw new ArgumentException($"{value.Key} needs a number, and the command carried none.");
}
