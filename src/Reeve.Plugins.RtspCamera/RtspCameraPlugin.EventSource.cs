using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Plugins.RtspCamera;

public sealed partial class RtspCameraPlugin : IPeerCallHandler
{
    public static readonly TimeSpan MinEventSourceTtl = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MaxEventSourceTtl = TimeSpan.FromMinutes(5);

    private readonly object _eventSourceGate = new();
    private EventSourceAttachment? _eventSource;

    private sealed record EventSourceAttachment(
        Guid ProviderInstanceId,
        CameraEventSourceAttach Declared,
        DateTimeOffset ExpiresAt,
        CameraEventSourceState State);

    public async Task<string> HandlePeerCallAsync(
        PeerCallContext caller, string payload, CancellationToken ct)
    {
        var request = CameraEventSourceContract.ReadRequest(payload);
        if (request is null)
        {
            return Refuse("that is not a readable camera event-source frame");
        }

        if (request.ProtocolVersion != CameraEventSourceContract.ProtocolVersion)
        {
            return Refuse($"this camera speaks event-source protocol version "
                        + $"{CameraEventSourceContract.ProtocolVersion} and cannot read version "
                        + $"{request.ProtocolVersion}");
        }

        if (_sourceId is null || !string.Equals(request.DeviceSourceId, _sourceId, StringComparison.Ordinal))
        {
            return Refuse("this plugin does not own the camera that frame is addressed to");
        }

        return request.Verb switch
        {
            CameraEventSourceContract.AttachVerb => await AttachAsync(caller, request, ct).ConfigureAwait(false),
            CameraEventSourceContract.StateVerb => await IngestStateAsync(caller, request, ct).ConfigureAwait(false),
            CameraEventSourceContract.EventVerb => await IngestEventAsync(caller, request, ct).ConfigureAwait(false),
            CameraEventSourceContract.HeartbeatVerb => Heartbeat(caller),
            CameraEventSourceContract.DetachVerb => await DetachAsync(caller, ct).ConfigureAwait(false),
            _ => Refuse("this camera does not know that verb"),
        };
    }

    private async Task<string> AttachAsync(
        PeerCallContext caller, CameraEventSourceRequest request, CancellationToken ct)
    {
        if (request.Attach is not { } declared)
        {
            return Refuse("an attach frame has to say what the source can report");
        }

        lock (_eventSourceGate)
        {
            var live = _eventSource;
            if (live is not null
                && live.ProviderInstanceId != caller.CallerInstanceId
                && live.ExpiresAt > UtcNow())
            {
                return Refuse("another event source is attached to this camera");
            }

            _eventSource = new EventSourceAttachment(
                caller.CallerInstanceId,
                declared,
                UtcNow() + Ttl(declared.TtlSeconds),
                live?.ProviderInstanceId == caller.CallerInstanceId ? live.State : new CameraEventSourceState());
        }

        LogEventSourceAttached(_host.Logger, caller.CallerInstanceId);

        await RepublishAsync(ct).ConfigureAwait(false);
        return Accept(attached: true, cameraName: _camera?.CameraName);
    }

    private async Task<string> IngestStateAsync(
        PeerCallContext caller, CameraEventSourceRequest request, CancellationToken ct)
    {
        if (request.State is not { } state)
        {
            return Refuse("a state frame has to carry a state");
        }

        if (!Renew(caller, attachment => attachment with { State = state }))
        {
            return Refuse(NotAttached);
        }

        await PublishCanonicalAsync(ct).ConfigureAwait(false);
        return Accept(attached: true);
    }

    private async Task<string> IngestEventAsync(
        PeerCallContext caller, CameraEventSourceRequest request, CancellationToken ct)
    {
        if (request.Event is not { } occurred)
        {
            return Refuse("an event frame has to carry an event");
        }

        if (!DeviceEventTypeTokens.KnownTypes.Contains(occurred.EventType)
            || !occurred.EventType.StartsWith("camera.", StringComparison.Ordinal))
        {
            return Refuse("a camera does not report events of that type");
        }

        if (!Renew(caller, attachment => attachment))
        {
            return Refuse(NotAttached);
        }

        if (_sourceId is null)
        {
            return Refuse(NotAttached);
        }

        await _host.DeviceEvents.DeviceEventOccurredAsync(
            _sourceId,
            new DeviceEventOccurredEvent(
                DeviceId: Guid.Empty,
                EventType: occurred.EventType,
                Payload: new DeviceEventPayload(
                    ObjectClass: occurred.ObjectClass,
                    Zone: occurred.Zone,
                    Confidence: occurred.Confidence)
                {
                    SoundClass = occurred.SoundClass,
                },
                OccurredAtUtc: occurred.OccurredAtUtc),
            rawPayload: null,
            observedAtUtc: null,
            ct).ConfigureAwait(false);

        return Accept(attached: true);
    }

    private string Heartbeat(PeerCallContext caller)
        => Accept(attached: Renew(caller, attachment => attachment), cameraName: _camera?.CameraName);

    private async Task<string> DetachAsync(PeerCallContext caller, CancellationToken ct)
    {
        var detached = false;
        lock (_eventSourceGate)
        {
            if (_eventSource?.ProviderInstanceId == caller.CallerInstanceId)
            {
                _eventSource = null;
                detached = true;
            }
        }

        if (detached)
        {
            await RepublishAsync(ct).ConfigureAwait(false);
        }

        return Accept(attached: false, cameraName: _camera?.CameraName);
    }

    private async Task ExpireEventSourceIfStaleAsync(CancellationToken ct)
    {
        var expired = false;
        lock (_eventSourceGate)
        {
            if (_eventSource is { } attachment && attachment.ExpiresAt <= UtcNow())
            {
                _eventSource = null;
                expired = true;
            }
        }

        if (!expired)
        {
            return;
        }

        _host.Logger.LogWarning(
            "The event source for this camera stopped reporting, so its motion and detections are no longer "
          + "offered on the device.");
        await RepublishAsync(ct).ConfigureAwait(false);
    }

    private async Task RepublishAsync(CancellationToken ct)
    {
        if (_camera is null || _sourceId is null || PtzUnasked)
        {
            return;
        }

        await _host.DeviceEvents.DeviceDiscoveredAsync(
            CameraCanonicalProjection.ToDiscovered(_sourceId, _camera.CameraName, DeclaredEventSource(), _ptzRange), ct)
            .ConfigureAwait(false);
        _declared = true;
        await PublishCanonicalAsync(ct).ConfigureAwait(false);
    }

    private void ForgetEventSource()
    {
        lock (_eventSourceGate)
        {
            _eventSource = null;
        }
    }

    private CameraEventSourceAttach? DeclaredEventSource() => Live()?.Declared;

    private CameraEventSourceState? AttachedState() => Live()?.State;

    private EventSourceAttachment? Live()
    {
        lock (_eventSourceGate)
        {
            return _eventSource is { } attachment && attachment.ExpiresAt > UtcNow() ? attachment : null;
        }
    }

    private bool Renew(PeerCallContext caller, Func<EventSourceAttachment, EventSourceAttachment> change)
    {
        lock (_eventSourceGate)
        {
            if (_eventSource is not { } attachment
                || attachment.ProviderInstanceId != caller.CallerInstanceId
                || attachment.ExpiresAt <= UtcNow())
            {
                return false;
            }

            _eventSource = change(attachment) with
            {
                ExpiresAt = UtcNow() + Ttl(attachment.Declared.TtlSeconds),
            };
            return true;
        }
    }

    private static TimeSpan Ttl(int seconds)
    {
        var asked = TimeSpan.FromSeconds(Math.Max(seconds, 0));
        return asked < MinEventSourceTtl ? MinEventSourceTtl
            : asked > MaxEventSourceTtl ? MaxEventSourceTtl
            : asked;
    }

    private const string NotAttached =
        "this camera has no event source attached for you; send an attach frame first";

    private static string Refuse(string reason)
        => CameraEventSourceContract.Write(new CameraEventSourceReply(Accepted: false, Reason: reason));

    private static string Accept(bool attached, string? cameraName = null)
        => CameraEventSourceContract.Write(
            new CameraEventSourceReply(Accepted: true, Attached: attached, CameraName: cameraName));

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {ProviderInstanceId} now reports events for this camera.")]
    private static partial void LogEventSourceAttached(ILogger logger, Guid providerInstanceId);
}
