using System.Globalization;

namespace Reeve.Plugins.FrigateEvents.Frigate;

public sealed class FrigateCameraState
{
    private readonly object _gate = new();
    private Snapshot _current = new(null, null, null, null, null);

    public bool? Online => Volatile.Read(ref _current).Online;

    public bool? Motion => Volatile.Read(ref _current).Motion;

    public bool? MotionDetection => Volatile.Read(ref _current).MotionDetection;

    public int? MotionThreshold => Volatile.Read(ref _current).MotionThreshold;

    public bool? ObjectDetection => Volatile.Read(ref _current).ObjectDetection;

    public bool Apply(FrigateTopics topics, string topic, string payload)
    {
        var value = payload?.Trim() ?? string.Empty;

        lock (_gate)
        {
            var current = _current;
            var next = current;

            if (topic == topics.Available)
            {
                next = Availability(value) is { } online ? current with { Online = online } : current;
            }
            else if (topic == topics.Motion)
            {
                next = OnOff(value) is { } motion ? current with { Motion = motion } : current;
            }
            else if (topic == topics.MotionState)
            {
                next = OnOff(value) is { } detection ? current with { MotionDetection = detection } : current;
            }
            else if (topic == topics.DetectState)
            {
                next = OnOff(value) is { } objects ? current with { ObjectDetection = objects } : current;
            }
            else if (topic == topics.MotionThresholdState)
            {
                next = int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var threshold)
                    ? current with { MotionThreshold = threshold }
                    : current;
            }

            if (next == current)
            {
                return false;
            }

            Volatile.Write(ref _current, next);
            return true;
        }
    }

    private static bool? Availability(string value) => value.ToUpperInvariant() switch
    {
        "ONLINE" => true,
        "OFFLINE" or "STOPPED" => false,
        _ => null,
    };

    private static bool? OnOff(string value) => value.ToUpperInvariant() switch
    {
        "ON" => true,
        "OFF" => false,
        _ => null,
    };

    private sealed record Snapshot(
        bool? Online, bool? Motion, bool? MotionDetection, int? MotionThreshold, bool? ObjectDetection);
}
