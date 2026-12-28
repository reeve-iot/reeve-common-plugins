using Reeve.Contracts;
using Reeve.Plugins.Shared.Mqtt;

namespace Reeve.Plugins.FrigateEvents.Frigate;

internal sealed class FrigateMqttBridge : IAsyncDisposable
{
    private readonly IMqttConnection connection;
    private readonly FrigateTopics topics;
    private readonly Func<DeviceEventOccurredEvent, DateTimeOffset?, Task> eventOccurred;
    private readonly bool reportMotion;
    private readonly FrigateDetectionGate _gate = new();

    private readonly FrigateDetectionGate _plates = new();
    private readonly FrigateAudioOptions _audio;
    private readonly FrigateMotionHeartbeat? _heartbeat;
    private volatile bool _seedOwed;
    private volatile bool _disposed;
    private volatile bool _availabilitySeen;
    private volatile bool _cameraDisabled;
    private int _linkLost;
    private long? _listeningReportedAt;

    private const int FollowUpAsks = 2;
    private static readonly TimeSpan AskEvery = TimeSpan.FromSeconds(4);

    private readonly TimeProvider _clock;
    private readonly Action<Exception>? _backgroundFailed;
    private readonly Action<string, MqttPublishRefusedException>? _requestRefused;
    private readonly object _askGate = new();
    private ITimer? _askTimer;
    private int _asksLeft;

    public FrigateMqttBridge(IMqttConnection connection, FrigateTopics topics,
        Func<DeviceEventOccurredEvent, DateTimeOffset?, Task> eventOccurred,
        FrigateAudioOptions? audio = null, bool reportMotion = false, TimeProvider? clock = null,
        Action<Exception>? backgroundFailed = null, Action<string, MqttPublishRefusedException>? requestRefused = null)
    {
        this.connection = connection;
        this.topics = topics;
        this.eventOccurred = eventOccurred;
        this.reportMotion = reportMotion;
        _clock = clock ?? TimeProvider.System;
        _backgroundFailed = backgroundFailed;
        _requestRefused = requestRefused;
        _audio = audio ?? FrigateAudioOptions.Off;
        _heartbeat = reportMotion
            ? new FrigateMotionHeartbeat(_clock, CameraMotionReporting.RepeatEvery,
                () => connection.IsConnected, () => Volatile.Write(ref _linkLost, 1), SendMotionAsync,
                ReportBackgroundFailure)
            : null;
    }

    public FrigateCameraState State { get; } = new();

    public FrigateAudioState Audio { get; } = new();

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await connection.ConnectAsync(cancellationToken).ConfigureAwait(false);
        foreach (var filter in topics.SubscriptionsFor(_audio.SoundDetection, reportMotion))
        {
            await connection.SubscribeAsync(
                new MqttSubscription(filter, MqttReliability.AtLeastOnce, HandleAsync),
                cancellationToken).ConfigureAwait(false);
        }

        _audioRequestOwed = _audio.SoundDetection;
        await TryRequestAudioAsync(cancellationToken).ConfigureAwait(false);
        if (reportMotion)
        {
            _seedOwed = true;
            await TrySeedAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private volatile bool _audioRequestOwed;

    private async Task TryRequestAudioAsync(CancellationToken cancellationToken)
    {
        if (!_audioRequestOwed)
        {
            return;
        }

        try
        {
            await connection.PublishAsync(
                new MqttOutboundMessage(topics.AudioSet, "ON", MqttReliability.AtLeastOnce),
                cancellationToken).ConfigureAwait(false);
            _audioRequestOwed = false;
        }
        catch (MqttPublishRefusedException refusal)
        {
            _audioRequestOwed = false;
            _requestRefused?.Invoke(topics.AudioSet, refusal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    public Task RequestSeedAsync(CancellationToken cancellationToken)
    {
        if (!reportMotion) return Task.CompletedTask;
        _seedOwed = true;
        return TrySeedAsync(cancellationToken);
    }

    private async Task TrySeedAsync(CancellationToken cancellationToken)
    {
        if (!_seedOwed || _disposed) return;
        try
        {
            await connection.PublishAsync(
                new MqttOutboundMessage(topics.OnConnect, "", MqttReliability.AtLeastOnce), cancellationToken)
                .ConfigureAwait(false);
            _seedOwed = false;
        }
        catch (MqttPublishRefusedException refusal)
        {
            _seedOwed = false;
            _requestRefused?.Invoke(topics.OnConnect, refusal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }

    private Task SendMotionAsync()
        => eventOccurred(FrigateEventProjection.ToMotionDetected(), null);

    public bool HasHeardBroker { get; private set; }

    private async Task HandleAsync(MqttInboundMessage message, CancellationToken cancellationToken)
    {
        HasHeardBroker = true;
        NoteReconnect(message);
        await TryRequestAudioAsync(cancellationToken).ConfigureAwait(false);
        await TrySeedAsync(cancellationToken).ConfigureAwait(false);

        if (message.Topic == topics.Events)
        {
            var parsed = FrigateEventMessage.Parse(message.Payload);
            if (parsed is null || parsed.After.Camera != topics.CameraName)
            {
                return;
            }

            await EmitObjectAsync(parsed).ConfigureAwait(false);
            await EmitPlateAsync(parsed).ConfigureAwait(false);
            return;
        }

        if (topics.AudioSuffix(message.Topic) is { } suffix)
        {
            await HandleAudioAsync(suffix, message.Payload).ConfigureAwait(false);
            return;
        }

        State.Apply(topics, message.Topic, message.Payload);
        await ApplyMotionAsync(message).ConfigureAwait(false);
    }

    private void NoteReconnect(MqttInboundMessage message)
    {
        var restarted = Interlocked.Exchange(ref _linkLost, 0) == 1;
        if (message.Topic == topics.Available)
        {
            var online = string.Equals(message.Payload?.Trim(), "online", StringComparison.OrdinalIgnoreCase);
            restarted |= online && _availabilitySeen;
            _availabilitySeen = true;
        }

        if (!restarted) return;
        Audio.ForgetSounds();
        if (!reportMotion) return;
        _heartbeat?.Stop();
        _seedOwed = true;
        BeginFollowUpAsks();
    }

    private void BeginFollowUpAsks()
    {
        lock (_askGate)
        {
            _askTimer?.Dispose();
            _askTimer = null;
            if (_disposed) return;
            _asksLeft = FollowUpAsks;
            _askTimer = _clock.CreateTimer(tick => _ = AskAgainAsync(), null, AskEvery, AskEvery);
        }
    }

    private async Task AskAgainAsync()
    {
        lock (_askGate)
        {
            if (_asksLeft <= 0 || _disposed) return;
            if (--_asksLeft == 0)
            {
                _askTimer?.Dispose();
                _askTimer = null;
            }
        }

        try { await RequestSeedAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { ReportBackgroundFailure(ex); }
    }

    private void ReportBackgroundFailure(Exception exception) => _backgroundFailed?.Invoke(exception);

    private async Task ApplyMotionAsync(MqttInboundMessage message)
    {
        if (!reportMotion) return;
        if (message.Topic == topics.Motion)
            await ApplyMotionPayloadAsync(message).ConfigureAwait(false);
        else if (message.Topic == topics.MotionState && State.MotionDetection == false)
            _heartbeat!.Stop();
        else if (message.Topic == topics.Available
                 && !string.Equals(message.Payload?.Trim(), "online", StringComparison.OrdinalIgnoreCase))
            _heartbeat!.Stop();
        else if (message.Topic == topics.EnabledState)
            await ApplyEnabledStateAsync(message).ConfigureAwait(false);
        else if (message.Topic == topics.CameraActivity
                 && FrigateCameraActivity.IsMoving(message.Payload ?? string.Empty, topics.CameraName))
        {
            await _heartbeat!.StartAsync().ConfigureAwait(false);
        }
    }

    private async Task ApplyMotionPayloadAsync(MqttInboundMessage message)
    {
        var value = message.Payload?.Trim();
        if (string.Equals(value, "ON", StringComparison.OrdinalIgnoreCase)) await _heartbeat!.StartAsync().ConfigureAwait(false);
        else if (string.Equals(value, "OFF", StringComparison.OrdinalIgnoreCase)) _heartbeat!.Stop();
    }

    private async Task ApplyEnabledStateAsync(MqttInboundMessage message)
    {
        var value = message.Payload?.Trim();
        if (string.Equals(value, "OFF", StringComparison.OrdinalIgnoreCase))
        {
            _cameraDisabled = true;
            _heartbeat!.Stop();
        }
        else if (_cameraDisabled && string.Equals(value, "ON", StringComparison.OrdinalIgnoreCase))
        {
            _cameraDisabled = false;
            await RequestSeedAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task EmitObjectAsync(FrigateEventMessage parsed)
    {
        if (FrigateEventProjection.ToObjectDetected(parsed) is not { } occurred || !_gate.TryAdmit(parsed.After.Id))
        {
            return;
        }

        try
        {
            await eventOccurred(occurred, parsed.After.FrameTimeUtc).ConfigureAwait(false);
        }
        catch
        {
            _gate.Release(parsed.After.Id);
            throw;
        }
    }

    private async Task EmitPlateAsync(FrigateEventMessage parsed)
    {
        if (FrigateEventProjection.ToPlateRecognized(parsed) is not { } recognized)
        {
            return;
        }

        var key = $"{parsed.After.Id}|{recognized.Payload.Plate}";
        if (!_plates.TryAdmit(key))
        {
            return;
        }

        try
        {
            await eventOccurred(recognized, parsed.After.FrameTimeUtc).ConfigureAwait(false);
        }
        catch
        {
            _plates.Release(key);
            throw;
        }
    }

    private async Task HandleAudioAsync(string suffix, string payload)
    {
        var outcome = Audio.Apply(suffix, payload);

        if (outcome.SoundStarted is { } label)
        {
            await eventOccurred(FrigateEventProjection.ToSoundDetected(label), null).ConfigureAwait(false);
        }

        if (outcome.AudioArrived)
        {
            await ReportListeningAsync().ConfigureAwait(false);
        }
    }

    private async Task ReportListeningAsync()
    {
        if (_listeningReportedAt is { } reportedAt && _clock.GetElapsedTime(reportedAt) < CameraListeningReporting.RepeatEvery)
        {
            return;
        }

        _listeningReportedAt = _clock.GetTimestamp();
        IReadOnlyList<string?> sounds = Audio.Sounding;
        foreach (var label in sounds.Count == 0 ? [null] : sounds)
        {
            await eventOccurred(FrigateEventProjection.ToListening(label), null).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        lock (_askGate)
        {
            _askTimer?.Dispose();
            _askTimer = null;
        }

        _heartbeat?.Dispose();
        foreach (var filter in topics.SubscriptionsFor(_audio.SoundDetection, reportMotion))
        {
            await connection.UnsubscribeAsync(filter, CancellationToken.None).ConfigureAwait(false);
        }
    }
}

public sealed record FrigateAudioOptions(bool SoundDetection)
{
    public static readonly FrigateAudioOptions Off = new(false);
}
