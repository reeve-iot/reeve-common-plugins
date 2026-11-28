using System.Diagnostics.CodeAnalysis;

namespace Reeve.Plugins.FrigateEvents;

public static class CameraBinding
{
    public const string CameraDeviceIdKey = "CameraDeviceId";

    public static bool TryRead(
        IReadOnlyDictionary<string, string> config,
        [NotNullWhen(true)] out Guid? deviceId,
        out string? error)
    {
        deviceId = null;
        error = null;

        if (!config.TryGetValue(CameraDeviceIdKey, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            error = $"{CameraDeviceIdKey}: enter the id of the camera these detections belong to. Open the "
                  + "camera in Reeve and copy the id from the end of its address.";
            return false;
        }

        if (!Guid.TryParse(raw.Trim(), out var parsed) || parsed == Guid.Empty)
        {
            error = $"{CameraDeviceIdKey}: that is not a device id. It looks like "
                  + "0f8fad5b-d9cb-469f-a165-70867728950e, and Reeve shows it at the end of the camera's address.";
            return false;
        }

        deviceId = parsed;
        return true;
    }
}
