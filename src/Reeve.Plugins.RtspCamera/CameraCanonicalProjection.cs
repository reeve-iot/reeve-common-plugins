using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.Plugins.RtspCamera.Onvif;

namespace Reeve.Plugins.RtspCamera;

public static class CameraCanonicalProjection
{
    public const string MotionKey = "camera.motion";
    public const string MotionDetectionKey = "camera.motionDetection";

    public static DiscoveredCameraDevice ToDiscovered(
        string sourceId, string friendlyName, CameraEventSourceAttach? eventSource = null, PtzRange? ptz = null)
        => new(
            SourceId: sourceId,
            FriendlyName: friendlyName,
            SourceTopic: null,
            Motion: eventSource is { Motion: true }
                ? new DiscoveredToggleFeature(MotionKey, "Motion", IsControllable: false)
                : null,
            MotionDetection: eventSource is { MotionDetection: true }
                ? new DiscoveredToggleFeature(MotionDetectionKey, "Motion detection", IsControllable: false)
                : null,
            Pan: ptz is null ? null : PtzAxes.Pan(ptz),
            Tilt: ptz is null ? null : PtzAxes.Tilt(ptz),
            PtzMoving: ptz is null ? null : PtzAxes.Moving);

    public static CameraDevice ToCanonical(
        string sourceId,
        string friendlyName,
        bool online,
        CameraEventSourceState? events = null,
        DateTimeOffset? observedAt = null,
        PtzStatus? ptz = null)
        => new(
            Id: Guid.Empty,
            SourceId: sourceId,
            FriendlyName: friendlyName,
            Online: online,
            LastUpdateUtc: observedAt ?? DateTimeOffset.UtcNow,
            Motion: events?.Motion,
            MotionDetection: events?.MotionDetection,
            Pan: ptz is null ? null : PtzAxes.PanDegrees(ptz),
            Tilt: ptz is null ? null : PtzAxes.TiltDegrees(ptz),
            PtzMoving: ptz?.Moving);
}
