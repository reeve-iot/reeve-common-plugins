using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.Cameras;
using Reeve.Plugins.UniFiProtect.Protocol;

namespace Reeve.Plugins.UniFiProtect;

public sealed partial class UniFiProtectPlugin : ICameraPlaneIngestSource, ICameraMediaSource
{
    private static readonly string[] StreamQualities = ["high", "medium", "low"];

    public async ValueTask<CameraPlaneIngest?> GetPlaneIngestAsync(
        string deviceSourceId, CancellationToken cancellationToken = default)
    {
        if (_api is not { } api || _configuration is not { } configuration || Camera(deviceSourceId) is not { } camera)
        {
            return null;
        }

        var streams = await api.GetRtspsStreamsAsync(camera.Id, cancellationToken).ConfigureAwait(false);
        foreach (var quality in StreamQualities)
        {
            if (Uri.TryCreate(streams.Text(quality), UriKind.Absolute, out var address) && address.Scheme is "rtsps" or "rtsp")
            {
                return CameraPlaneIngest.Pull(configuration.OnConsole(address));
            }
        }

        LogNoStream(_logger, camera.Id);
        return null;
    }

    public ValueTask<CameraMediaOrigin?> GetMediaOriginAsync(
        string deviceSourceId, CancellationToken cancellationToken = default)
    {
        if (_configuration is not { } configuration || Camera(deviceSourceId) is not { } camera)
        {
            return ValueTask.FromResult<CameraMediaOrigin?>(null);
        }

        return ValueTask.FromResult<CameraMediaOrigin?>(new CameraMediaOrigin(
            configuration.BaseUri,
            ProtectConfiguration.SnapshotPath(camera.Id),
            MseStreamPath: null,
            new Dictionary<string, string> { [ProtectApiClient.ApiKeyHeader] = configuration.ApiKey }));
    }

    private static ProtectDeviceRef? Camera(string deviceSourceId)
        => ProtectDeviceRef.FromSourceId(deviceSourceId) is { Kind: ProtectDeviceKind.Camera } camera ? camera : null;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Camera {CameraId} has no RTSPS stream switched on in UniFi Protect, so it has no live picture. Switch one on in the camera's settings on the console.")]
    private static partial void LogNoStream(ILogger logger, string cameraId);
}
