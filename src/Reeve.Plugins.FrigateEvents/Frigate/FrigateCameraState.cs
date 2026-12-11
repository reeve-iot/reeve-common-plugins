using System.Globalization;

namespace Reeve.Plugins.FrigateEvents.Frigate;

public sealed class FrigateCameraState
{
    private readonly Lock _gate = new();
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
            var next = Next(current, topics, topic, value);

            if (next == current)
            {
                return false;
            }

            Volatile.Write(ref _current, next);
            return true;
        }
    }

    private static Snapshot Next(Snapshot current, FrigateTopics topics, string topic, string value)
    {
        if (topic == topics.Available)
        {
            return Availability(value) is { } online ? current with { Online = online } : current;
        }

        if (topic == topics.Motion)
        {
            return OnOff(value) is { } motion ? current with { Motion = motion } : current;
        }

        if (topic == topics.MotionState)
        {
            return OnOff(value) is { } detection ? current with { MotionDetection = detection } : current;
        }

        if (topic == topics.DetectState)
        {
            return OnOff(value) is { } objects ? current with { ObjectDetection = objects } : current;
        }

        if (topic == topics.MotionThresholdState)
        {
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var threshold)
                ? current with { MotionThreshold = threshold }
                : current;
        }

        return current;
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
