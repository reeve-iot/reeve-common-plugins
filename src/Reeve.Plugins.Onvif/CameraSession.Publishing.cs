using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.Onvif.Camera;
using Reeve.Plugins.Onvif.Events;

namespace Reeve.Plugins.Onvif;

internal sealed partial class CameraSession
{
    private readonly Dictionary<string, Published> _published = new(StringComparer.Ordinal);

    private bool _republish;
    private DateTimeOffset _nextHeartbeat;

    private sealed record Published(string DescriptionKey, string? StateKey, CanonicalDevice? State, bool Online);

    private sealed record Outlook(
        bool Online, IReadOnlyList<DeviceReport>? Reports, bool Motion);

    private async Task PublishAsync(CancellationToken live)
    {
        while (!live.IsCancellationRequested)
        {
            await _publish.WaitAsync(live).ConfigureAwait(false);
            try
            {
                await PublishOnceAsync(live).ConfigureAwait(false);
                lock (_gate)
                {
                    _publishProblem = null;
                }
            }
            catch (Exception ex) when (!live.IsCancellationRequested)
            {
                LogUnexpected(logger, ex, "reporting the camera");
                lock (_gate)
                {
                    _publishProblem = $"Reporting the camera to Reeve failed ({ex.GetType().Name}); the log has the reason.";
                }

                await Task.Delay(timings.Retry, clock, live).ConfigureAwait(false);
                _publish.Give();
            }
        }
    }

    private async Task PublishOnceAsync(CancellationToken live)
    {
        if (Look() is not { } outlook)
        {
            return;
        }

        if (!outlook.Online)
        {
            var remembered = await memory.GetDevicesAsync(live).ConfigureAwait(false);
            foreach (var id in remembered.Prepend(OnvifCanonical.CameraId(instance)).Where(id => !_published.ContainsKey(id)).Distinct().ToList())
            {
                await LoseAsync(id, new Published("", null, OnvifCanonical.Unmet(instance, id), false), live).ConfigureAwait(false);
            }

            foreach (var (id, known) in _published.Where(p => p.Value.Online).ToList())
            {
                await LoseAsync(id, known, live).ConfigureAwait(false);
            }

            return;
        }

        if (IsPublished)
        {
            await DeliverEventsAsync(live).ConfigureAwait(false);
        }

        if (outlook.Reports is { } reports)
        {
            await PublishAsync(reports, live).ConfigureAwait(false);
            await DeliverEventsAsync(live).ConfigureAwait(false);
        }

        await BeatWhileMovingAsync(outlook.Motion, live).ConfigureAwait(false);
    }

    private bool IsPublished => _published.GetValueOrDefault(OnvifCanonical.CameraId(instance)) is { Online: true };

    private async Task DeliverEventsAsync(CancellationToken live)
    {
        while (NextEvent() is { } occurred)
        {
            await EmitAsync(occurred, live).ConfigureAwait(false);
            lock (_gate)
            {
                if (_waiting.TryPeek(out var first) && ReferenceEquals(first, occurred))
                {
                    _waiting.Dequeue();
                }
            }
        }
    }

    private DeviceEventOccurredEvent? NextEvent()
    {
        lock (_gate)
        {
            while (_waiting.TryPeek(out var occurred))
            {
                if (clock.GetUtcNow() - occurred.OccurredAtUtc <= timings.OldestEvent)
                {
                    return occurred;
                }

                _waiting.Dequeue();
                LogEventTooOld(logger, occurred.EventType, occurred.OccurredAtUtc);
            }

            return null;
        }
    }

    private async Task PublishAsync(IReadOnlyList<DeviceReport> reports, CancellationToken live)
    {
        foreach (var report in reports)
        {
            await PublishAsync(report, live).ConfigureAwait(false);
        }

        await memory.RememberAsync(reports.Select(report => report.SourceId), live).ConfigureAwait(false);

        foreach (var (id, known) in _published.Where(p => p.Value.Online && reports.All(r => r.SourceId != p.Key)).ToList())
        {
            await LoseAsync(id, known, live).ConfigureAwait(false);
        }
    }

    private Outlook? Look()
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            if (_republish)
            {
                _republish = false;
                foreach (var (id, known) in _published.ToList())
                {
                    _published[id] = known with { DescriptionKey = "", StateKey = null };
                }
            }

            if (!_online || _camera is null)
            {
                return _problem is null ? null : new Outlook(false, null, false);
            }

            var settled = _settled || now >= _settleBy;
            if (!settled && !IsPublished)
            {
                return null;
            }

            if (!settled)
            {
                return new Outlook(true, null, _board.State(CameraSignal.Motion) is true);
            }

            return new Outlook(true, Reports(_camera, now), _board.State(CameraSignal.Motion) is true);
        }
    }

    private List<DeviceReport> Reports(CameraDescription camera, DateTimeOffset now)
    {
        var name = OnvifCanonical.Name(camera.Information);
        var reports = new List<DeviceReport> { OnvifCanonical.Camera(instance, name, camera, _board, now) };
        if (_board.Offers(CameraSignal.Tamper))
        {
            reports.Add(OnvifCanonical.Tamper(instance, name, _board, now));
        }

        reports.AddRange(_board.Inputs.Select(token => OnvifCanonical.Input(instance, name, token, _board, now)));
        reports.AddRange(camera.Relays.Select(relay => OnvifCanonical.Relay(instance, name, relay.Token, RelayState(relay.Token, now), now)));
        return reports;
    }

    private bool? RelayState(string token, DateTimeOffset now)
    {
        if (_board.State(CameraSignal.Relay, token) is { } reported)
        {
            return reported;
        }

        return _commandedRelays.TryGetValue(token, out var commanded)
            ? commanded.Active && !(commanded.Until <= now)
            : null;
    }

    private async Task PublishAsync(DeviceReport report, CancellationToken live)
    {
        var known = _published.GetValueOrDefault(report.SourceId);
        if (known?.DescriptionKey != report.DescriptionKey)
        {
            await sink.DeviceDiscoveredAsync(report.Description, live).ConfigureAwait(false);
            known = new Published(report.DescriptionKey, StateKey: null, known?.State, known?.Online is true);
            _published[report.SourceId] = known;
        }

        if (report.State is { } state && known.StateKey != report.StateKey)
        {
            await sink.DeviceStateChangedAsync(report.SourceId, state, null, live).ConfigureAwait(false);
            known = known with { StateKey = report.StateKey, State = state };
            _published[report.SourceId] = known;
        }

        if (!known.Online)
        {
            await sink.DeviceAvailabilityChangedAsync(report.SourceId, true, live).ConfigureAwait(false);
            _published[report.SourceId] = known with { Online = true };
        }
    }

    private async Task LoseAsync(string id, Published known, CancellationToken live)
    {
        if (Unknown(known.State) is { } state)
        {
            await sink.DeviceStateChangedAsync(id, state with { LastUpdateUtc = clock.GetUtcNow() }, null, live).ConfigureAwait(false);
        }

        await sink.DeviceAvailabilityChangedAsync(id, false, live).ConfigureAwait(false);
        _published[id] = known with { StateKey = null, State = null, Online = false };
    }

    private static CanonicalDevice? Unknown(CanonicalDevice? state) => state switch
    {
        CameraDevice camera => camera with { Online = false, Motion = null, PtzMoving = null },
        SensorDevice sensor => sensor with { Online = false, TamperDetected = null, ContactOpen = null },
        _ => null,
    };

    private Task EmitAsync(DeviceEventOccurredEvent occurred, CancellationToken live) =>
        sink.DeviceEventOccurredAsync(
            OnvifCanonical.CameraId(instance), occurred, rawPayload: null, observedAtUtc: occurred.OccurredAtUtc, live);

    private async Task BeatWhileMovingAsync(bool motion, CancellationToken live)
    {
        var now = clock.GetUtcNow();
        if (!motion)
        {
            _nextHeartbeat = default;
            return;
        }

        if (now < _nextHeartbeat)
        {
            return;
        }

        await EmitAsync(
            new DeviceEventOccurredEvent(Guid.Empty, DeviceEventTypeTokens.CameraMotionDetected, new DeviceEventPayload(), now), live)
            .ConfigureAwait(false);
        _nextHeartbeat = now + (timings.Beat * 0.75);
    }
}
