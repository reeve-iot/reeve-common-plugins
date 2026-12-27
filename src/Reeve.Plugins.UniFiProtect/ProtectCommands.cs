using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.UniFiProtect.Protocol;

namespace Reeve.Plugins.UniFiProtect;

internal static class ProtectCommands
{
    private const string LightDeviceSettings = "lightDeviceSettings";

    public static JsonObject ToPatch(ProtectDeviceKind kind, DeviceCommand command)
    {
        if (command.Values.Count == 0)
        {
            throw new ArgumentException("The command carries no value, so nothing was sent.");
        }

        var patch = new JsonObject();
        foreach (var value in command.Values)
        {
            Apply(kind, value, patch);
        }

        return patch;
    }

    public static bool ChangesLightLevel(JsonObject patch) => patch.ContainsKey(LightDeviceSettings);

    public static void CompleteLightSettings(JsonObject patch, JsonObject light)
    {
        if (light.Child(LightDeviceSettings)?.DeepClone() is not JsonObject settings)
        {
            return;
        }

        ProtectJson.MergeInto(settings, patch.Child(LightDeviceSettings)!);
        patch[LightDeviceSettings] = settings;
    }

    private static void Apply(ProtectDeviceKind kind, DeviceCommandValue value, JsonObject patch)
    {
        switch (kind, value.Key)
        {
            case (ProtectDeviceKind.Camera, "camera.hdrMode"):
                patch["hdrType"] = Toggle(value) ? "auto" : "off";
                break;
            case (ProtectDeviceKind.Camera, "camera.statusLight"):
                patch["ledSettings"] = new JsonObject { ["isEnabled"] = Toggle(value) };
                break;
            case (ProtectDeviceKind.Camera, "camera.microphoneVolume"):
                patch["micVolume"] = (int)Math.Round(Number(value, 1, 100));
                break;
            case (ProtectDeviceKind.Light, "light.isOn"):
                patch["isLightForceEnabled"] = Toggle(value);
                break;
            case (ProtectDeviceKind.Light, "light.brightness"):
                patch[LightDeviceSettings] = new JsonObject
                {
                    ["ledLevel"] = ProtectVocabulary.PercentToLedLevel(
                        Number(value, ProtectVocabulary.LedLevelToPercent(ProtectVocabulary.MinLedLevel), 100)),
                };
                break;
            default:
                throw new ArgumentException(
                    $"A UniFi Protect {kind.Singular()} cannot be commanded through {value.Key}, so nothing was sent.");
        }
    }

    private static bool Toggle(DeviceCommandValue value)
        => value.BoolValue ?? throw new ArgumentException($"{value.Key} needs an on or off value, so nothing was sent.");

    private static double Number(DeviceCommandValue value, double minimum, double maximum)
        => value.NumberValue is { } number && number >= minimum && number <= maximum
            ? number
            : throw new ArgumentException(
                $"{value.Key} needs a number from {minimum} to {maximum}, so nothing was sent.");
}
