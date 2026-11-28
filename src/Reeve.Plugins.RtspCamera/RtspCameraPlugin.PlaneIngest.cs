using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Plugins.RtspCamera;

public sealed partial class RtspCameraPlugin
{
    public ValueTask<CameraPlaneIngest?> GetPlaneIngestAsync(
        string deviceSourceId, CancellationToken cancellationToken = default)
    {
        var camera = _camera;
        if (camera is null || _sourceId is null
            || !string.Equals(deviceSourceId, _sourceId, StringComparison.Ordinal))
        {
            return ValueTask.FromResult<CameraPlaneIngest?>(null);
        }

        return ValueTask.FromResult<CameraPlaneIngest?>(
            CameraPlaneIngest.Pull(new Uri(camera.StreamUrl.Value), camera.Username, camera.Password));
    }
}
