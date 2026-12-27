using System.Text.Json.Nodes;
using Reeve.Contracts;
using Reeve.Plugins.UniFiProtect.Protocol;

namespace Reeve.Plugins.UniFiProtect;

internal sealed record CameraSignal(string CameraId, DeviceEventOccurredEvent Event);

internal sealed record TrackedChange(IReadOnlyList<CameraSignal> Signals, string? MotionChangedCameraId)
{
    public static TrackedChange None { get; } = new([], null);
}

internal sealed class ProtectEventTracker(TimeProvider clock)
{
    internal static readonly TimeSpan OpenEventLifetime = TimeSpan.FromMinutes(10);
    private const int ClosedMemory = 256;
    private const string MotionType = "motion";

    private static readonly HashSet<string> TrackedTypes = new(StringComparer.Ordinal)
    {
        MotionType, "ring", "smartDetectZone", "smartDetectLine", "smartDetectLoiterZone", "smartAudioDetect",
    };

    private readonly Dictionary<string, OpenEvent> _open = new(StringComparer.Ordinal);
    private readonly HashSet<string> _closed = new(StringComparer.Ordinal);
    private readonly Queue<string> _closedOrder = new();

    private sealed class OpenEvent
    {
        public string? Type { get; set; }
        public string? CameraId { get; set; }
        public DateTimeOffset? Start { get; set; }
        public HashSet<string> Reported { get; } = new(StringComparer.Ordinal);
        public bool Announced { get; set; }
        public DateTimeOffset LastHeard { get; set; }
    }

    public bool HasMotion(string cameraId)
        => _open.Values.Any(open => open.Type == MotionType && open.CameraId == cameraId);

    public IReadOnlyList<string> CamerasInMotion()
        => _open.Values.Where(open => open is { Type: MotionType, CameraId: not null })
            .Select(open => open.CameraId!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    public void ForgetMotion()
    {
        foreach (var id in _open.Where(entry => entry.Value.Type == MotionType).Select(entry => entry.Key).ToList())
        {
            _open.Remove(id);
        }
    }

    public TrackedChange Apply(JsonObject item)
    {
        if (item.Text("id") is not { Length: > 0 } id || _closed.Contains(id))
        {
            return TrackedChange.None;
        }

        if (!_open.TryGetValue(id, out var open))
        {
            if (item.Text("type") is not { } type || !TrackedTypes.Contains(type) || item.Text("device") is null)
            {
                return TrackedChange.None;
            }

            open = new OpenEvent();
            _open[id] = open;
        }

        var cameraId = open.CameraId ?? item.Text("device")!;
        var hadMotion = HasMotion(cameraId);
        open.Type ??= item.Text("type");
        open.CameraId = cameraId;
        open.Start ??= item.UnixMilliseconds("start");
        open.LastHeard = clock.GetUtcNow();

        var signals = Signals(id, open, item.Texts("smartDetectTypes"));
        if (item.IsPresent("end"))
        {
            Close(id);
        }

        return new TrackedChange(signals, hadMotion != HasMotion(cameraId) ? cameraId : null);
    }

    public IReadOnlyList<string> ExpireStale()
    {
        var deadline = clock.GetUtcNow() - OpenEventLifetime;
        var stale = _open.Where(entry => entry.Value.LastHeard <= deadline).ToList();
        var affected = new List<string>();
        foreach (var (id, open) in stale)
        {
            var hadMotion = open.CameraId is { } cameraId && HasMotion(cameraId);
            Close(id);
            if (hadMotion && !HasMotion(open.CameraId!))
            {
                affected.Add(open.CameraId!);
            }
        }

        return affected;
    }

    private List<CameraSignal> Signals(string id, OpenEvent open, IReadOnlyList<string> detected)
    {
        var signals = new List<CameraSignal>();
        var occurredAt = open.Start ?? clock.GetUtcNow();
        switch (open.Type)
        {
            case "ring" when !open.Announced:
                open.Announced = true;
                signals.Add(Signal(open, DeviceEventTypeTokens.CameraDoorbellPressed, new DeviceEventPayload { EventId = id }, occurredAt));
                break;
            case "smartDetectZone" or "smartDetectLine" or "smartDetectLoiterZone":
                signals.AddRange(detected
                    .Where(open.Reported.Add)
                    .Select(ProtectVocabulary.ObjectClass)
                    .OfType<string>()
                    .Select(objectClass => Signal(open, DeviceEventTypeTokens.CameraObjectDetected,
                        new DeviceEventPayload(ObjectClass: objectClass) { EventId = id }, occurredAt)));
                break;
            case "smartAudioDetect":
                signals.AddRange(detected
                    .Where(open.Reported.Add)
                    .Select(ProtectVocabulary.SoundClass)
                    .OfType<string>()
                    .Select(soundClass => Signal(open, DeviceEventTypeTokens.CameraSoundDetected,
                        new DeviceEventPayload { EventId = id, SoundClass = soundClass }, occurredAt)));
                break;
        }

        return signals;
    }

    private static CameraSignal Signal(
        OpenEvent open, string eventType, DeviceEventPayload payload, DateTimeOffset occurredAt)
        => new(open.CameraId!, new DeviceEventOccurredEvent(Guid.Empty, eventType, payload, occurredAt));

    private void Close(string id)
    {
        _open.Remove(id);
        if (!_closed.Add(id))
        {
            return;
        }

        _closedOrder.Enqueue(id);
        if (_closedOrder.Count > ClosedMemory)
        {
            _closed.Remove(_closedOrder.Dequeue());
        }
    }
}
