using Reeve.Contracts;

namespace Reeve.Plugins.FrigateEvents.Frigate;

public static class FrigateEventProjection
{
    public static DeviceEventOccurredEvent? ToObjectDetected(FrigateEventMessage message)
        => message.After.Label.Length == 0 || message.After.FalsePositive ? null : new DeviceEventOccurredEvent(
            DeviceId: Guid.Empty,
            EventType: DeviceEventTypeTokens.CameraObjectDetected,
            Payload: new DeviceEventPayload(
                ObjectClass: message.After.Label,
                Zone: message.After.Zone,
                Confidence: message.After.Score is { } score and >= 0 and <= 1 ? score : null)
            {
                EventId = message.After.Id,
            },
            OccurredAtUtc: DateTimeOffset.UtcNow);

    public static DeviceEventOccurredEvent? ToPlateRecognized(FrigateEventMessage message)
    {
        var plate = message.After.Plate?.Trim();
        if (string.IsNullOrEmpty(plate) || message.After.FalsePositive)
        {
            return null;
        }

        return new DeviceEventOccurredEvent(
            DeviceId: Guid.Empty,
            EventType: DeviceEventTypeTokens.CameraPlateRecognized,
            Payload: new DeviceEventPayload(ObjectClass: message.After.Label, Zone: message.After.Zone)
            {
                EventId = message.After.Id,
                Plate = plate,
                PlateScore = message.After.PlateScore is { } score and >= 0 and <= 1 ? score : null,
            },
            OccurredAtUtc: DateTimeOffset.UtcNow);
    }

    public static DeviceEventOccurredEvent ToSoundDetected(string label)
        => new(
            DeviceId: Guid.Empty,
            EventType: DeviceEventTypeTokens.CameraSoundDetected,
            Payload: new DeviceEventPayload { SoundClass = label },
            OccurredAtUtc: DateTimeOffset.UtcNow);

    public static DeviceEventOccurredEvent ToListening(string? label)
        => new(Guid.Empty, DeviceEventTypeTokens.CameraListening, new DeviceEventPayload { SoundClass = label }, DateTimeOffset.UtcNow);

    public static DeviceEventOccurredEvent ToMotionDetected()
        => new(Guid.Empty, DeviceEventTypeTokens.CameraMotionDetected, new DeviceEventPayload(), DateTimeOffset.UtcNow);

}

public sealed class FrigateDetectionGate
{
    private const int Capacity = 64;
    private readonly Queue<string> _order = new();
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    public bool TryAdmit(string key)
    {
        lock (_seen)
        {
            if (!_seen.Add(key))
            {
                return false;
            }

            _order.Enqueue(key);
            if (_order.Count > Capacity)
            {
                _seen.Remove(_order.Dequeue());
            }

            return true;
        }
    }

    public void Release(string key)
    {
        lock (_seen)
        {
            if (!_seen.Remove(key))
            {
                return;
            }

            var kept = _order.Where(id => !string.Equals(id, key, StringComparison.Ordinal))
                .ToArray();
            _order.Clear();
            foreach (var id in kept)
            {
                _order.Enqueue(id);
            }
        }
    }
}
