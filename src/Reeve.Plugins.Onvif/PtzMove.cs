using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.Onvif.Camera;
using Reeve.Plugins.Shared.Onvif;

namespace Reeve.Plugins.Onvif;

internal sealed record PtzMove(double? X, double? Y, double? Zoom, string? Preset)
{
    public static PtzMove Read(DeviceCommand command, PtzOffer? offer)
    {
        var move = new PtzMove(null, null, null, null);
        foreach (var value in command.Values)
        {
            move = value.Key switch
            {
                PtzAxes.PanKey when offer?.PanTilt is { } range =>
                    move with { X = Math.Clamp(Number(value) / PtzAxes.PanDegreesPerUnit, range.MinX, range.MaxX) },
                PtzAxes.TiltKey when offer?.PanTilt is { } range =>
                    move with { Y = Math.Clamp(Number(value) / PtzAxes.TiltDegreesPerUnit, range.MinY, range.MaxY) },
                OnvifCanonical.ZoomKey when offer?.Zoom is { } range =>
                    move with { Zoom = OnvifCanonical.ZoomPosition(range, Number(value)) },
                OnvifCanonical.PtzPresetKey when offer?.Presets is { Count: > 0 } presets =>
                    move with { Preset = Token(value, presets) },
                _ => throw new NotSupportedException($"This camera does not offer {value.Key}."),
            };
        }

        return move is { Preset: null } or { X: null, Y: null, Zoom: null }
            ? move
            : throw new ArgumentException("A command moves the camera to a preset or to a position, not to both.");
    }

    private static string Token(DeviceCommandValue value, IReadOnlyList<PtzPreset> presets)
    {
        var wanted = value.TextValue ?? value.TokenValue
            ?? throw new ArgumentException($"{value.Key} needs the name of a preset, and the command carried none.");
        return presets.FirstOrDefault(p => p.Name == wanted)?.Token
            ?? throw new ArgumentException($"The camera has no preset named '{wanted}'.");
    }

    private static double Number(DeviceCommandValue value) =>
        value.NumberValue is { } number && double.IsFinite(number)
            ? number
            : throw new ArgumentException($"{value.Key} needs a number, and the command carried none.");
}
