using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Shared.Mqtt;
using Reeve.Plugins.FrigateEvents.Frigate;

namespace Reeve.Plugins.FrigateEvents;

public sealed partial class FrigateEventsPlugin : IInputPlugin
{
    private const string EventsResource = "events";

    private const string FeedRole = "frigate-events";

    private readonly IReadOnlyDictionary<string, string> _config;
    private readonly IPluginHostServices _host;
    private readonly IPluginConnectionOwnership? _ownership;
    private readonly TimeProvider? _clock;

    private readonly SemaphoreSlim _bridgeGate = new(1, 1);
    private readonly Guid _instanceId;
    private IMqttConnection? _connection;
    private FrigateMqttBridge? _bridge;

    private readonly SemaphoreSlim _leaseGate = new(1, 1);
    private IPluginConnectionLease? _emitLease;

    private volatile bool _stopped;

    private Guid _cameraDeviceId;
    private CameraEventFeedConfiguration? _feed;
    private IReadOnlyList<string> _configurationErrors = Array.Empty<string>();

    private volatile string? _bindingFailure;

    private volatile string? _feedFailure;

    private volatile string? _motionFailure;


    public FrigateEventsPlugin(
        Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host,
        TimeProvider? clock = null)
    {
        (_instanceId, _config, _host) = (instanceId, config, host);
        _ownership = host.TryGet<IPluginConnectionOwnership>();
        _clock = clock;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var bindingRead = CameraBinding.TryRead(_config, out var deviceId, out var bindingError);
        var feedRead = CameraEventFeedConfiguration.TryRead(_config, out var feed, out var feedErrors);

        var problems = new List<string>();
        if (!bindingRead)
        {
            problems.Add(bindingError!);
        }

        problems.AddRange(feedErrors);

        if (feedRead && feed is null)
        {
            problems.Add($"{CameraEventFeedConfiguration.MqttHostKey}: enter the address of the MQTT broker "
                       + "your Frigate publishes to.");
        }

        if (problems.Count > 0)
        {
            _configurationErrors = problems;
            foreach (var problem in problems)
            {
                _host.Logger.LogWarning("This Frigate event source is not configured: {Error}", problem);
            }

            return;
        }

        _stopped = false;
        _configurationErrors = Array.Empty<string>();
        _cameraDeviceId = deviceId!.Value;
        _feed = feed;

        await DescribeCameraAsync(cancellationToken).ConfigureAwait(false);
        await OpenFeedAsync(feed!, cancellationToken).ConfigureAwait(false);
    }

    private async Task DescribeCameraAsync(CancellationToken cancellationToken)
    {
        var devices = _host.TryGet<IDeviceReadAccess>();
        if (devices is null)
        {
            return;
        }

        try
        {
            var device = await devices.GetDeviceAsync(_cameraDeviceId, cancellationToken).ConfigureAwait(false);
            if (device is null)
            {
                _bindingFailure = $"no camera with id {_cameraDeviceId} is visible to this plugin — check the "
                                + "id, and that it is a camera";
                return;
            }

            if (!string.Equals(device.DeviceType, "Camera", StringComparison.OrdinalIgnoreCase))
            {
                _bindingFailure = $"device {_cameraDeviceId} is a {device.DeviceType}, not a camera";
                return;
            }

            _bindingFailure = null;
            LogReportingCamera(_host.Logger, device.FriendlyName);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogCameraReadFailed(_host.Logger, ex.Message);
        }
    }

    private async Task OpenFeedAsync(CameraEventFeedConfiguration feed, CancellationToken cancellationToken)
    {
        var broker = _host.TryGet<IMqttBroker>() ?? new MqttNetBroker(_host, _instanceId);

        await _bridgeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        IMqttConnection? connection = null;
        try
        {
            connection = broker.Open(new MqttConnectionOptions(
                Role: FeedRole,
                Host: feed.MqttHost,
                Port: feed.MqttPort,
                Username: feed.MqttUsername,
                Password: feed.MqttPassword,
                UseTls: feed.MqttUseTls,
                UseMqtt5: feed.UseMqtt5));

            var bridge = new FrigateMqttBridge(
                connection,
                new FrigateTopics(feed.TopicPrefix, feed.CameraKey),
                ReportAsync,
                new FrigateAudioOptions(feed.SoundDetection),
                feed.ReportMotion,
                _clock,
                ex => LogBackgroundFailed(_host.Logger, ex),
                (topic, refusal) => _host.Logger.LogWarning("Frigate could not be asked on {Topic}: {Reason}", topic, refusal.Message));

            await bridge.StartAsync(cancellationToken).ConfigureAwait(false);
            _feedFailure = null;
            (_connection, _bridge) = (connection, bridge);
        }
        catch (Exception ex)
        {
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }

            if (ex is OperationCanceledException)
            {
                throw;
            }

            _feedFailure = $"your broker at {feed.MqttHost}:{feed.MqttPort} is not answering ({ex.Message})";
            _host.Logger.LogWarning(
                "The broker at {MqttHost}:{MqttPort} did not answer ({Reason}) — nothing will be reported "
              + "for this camera until this plugin is started again.",
                feed.MqttHost, feed.MqttPort, ex.Message);
        }
        finally
        {
            _bridgeGate.Release();
        }
    }

    private async Task ReportAsync(DeviceEventOccurredEvent occurred, DateTimeOffset? frameTimeUtc)
    {
        var events = _host.TryGet<IDeviceEventContribution>();
        if (events is null)
        {
            _bindingFailure = "the permission to report events onto another plugin's device was not granted";
            return;
        }

        if (!await MayForwardAsync(CancellationToken.None).ConfigureAwait(false))
        {
            return;
        }

        var accepted = await events.ContributeEventAsync(
            _cameraDeviceId, occurred, observedAtUtc: frameTimeUtc, CancellationToken.None).ConfigureAwait(false);

        var isMotion = occurred.EventType == DeviceEventTypeTokens.CameraMotionDetected;
        if (accepted)
        {
            if (isMotion) _motionFailure = null;
            else _bindingFailure = null;
            return;
        }

        if (isMotion)
        {
            _motionFailure = $"the host would not take the motion heartbeat for camera {_cameraDeviceId} — check "
                           + "that it is a camera and that this plugin is granted cameras";
            return;
        }

        _bindingFailure = $"the host would not take a report for camera {_cameraDeviceId} — check the id, and "
                        + "that this plugin is granted cameras";
    }

    private async Task<bool> MayForwardAsync(CancellationToken cancellationToken)
    {
        if (_stopped) return false;
        if (_ownership is null)
        {
            return true;
        }

        var acquired = false;
        await _leaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_stopped) return false;
            if (await ProbeEmitLeaseAsync(cancellationToken).ConfigureAwait(false) is { } stillOwned)
            {
                return stillOwned;
            }

            if (_stopped) return false;
            if (!await TryTakeEmitLeaseAsync(cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            acquired = _emitLease is not null;
        }
        finally
        {
            _leaseGate.Release();
        }

        if (acquired && _bridge is not null)
        {
            try { await _bridge.RequestSeedAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }

        return acquired;
    }

    private async Task<bool?> ProbeEmitLeaseAsync(CancellationToken cancellationToken)
    {
        if (_emitLease is null)
        {
            return null;
        }

        try
        {
            if (await _emitLease.IsStillOwnedAsync(cancellationToken).ConfigureAwait(false))
            {
                return !_stopped;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _host.Logger.LogWarning("Lost the event lease while probing it: {Reason}", ex.Message);
        }

        await ReleaseLeaseAsync().ConfigureAwait(false);
        return null;
    }

    private async Task<bool> TryTakeEmitLeaseAsync(CancellationToken cancellationToken)
    {
        try
        {
            _emitLease = await _ownership!.TryAcquireAsync(EventsResource, cancellationToken)
                .ConfigureAwait(false);
            if (_stopped)
            {
                await ReleaseLeaseAsync().ConfigureAwait(false);
                return false;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _host.Logger.LogWarning("Could not take the event lease: {Reason}", ex.Message);
            return false;
        }

        return true;
    }

    private async Task ReleaseLeaseAsync()
    {
        var lease = Interlocked.Exchange(ref _emitLease, null);
        if (lease is null)
        {
            return;
        }

        try
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _host.Logger.LogWarning("Could not release the event lease: {Reason}", ex.Message);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopped = true;
        await StopFeedAsync().ConfigureAwait(false);
        await ReleaseLeaseUnderGateAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ReleaseLeaseUnderGateAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _leaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await ReleaseLeaseAsync().ConfigureAwait(false);
            return;
        }

        try
        {
            await ReleaseLeaseAsync().ConfigureAwait(false);
        }
        finally
        {
            _leaseGate.Release();
        }
    }

    private async Task StopFeedAsync()
    {
        await _bridgeGate.WaitAsync().ConfigureAwait(false);
        FrigateMqttBridge? bridge;
        IMqttConnection? connection;
        try
        {
            (bridge, connection) = (_bridge, _connection);
            (_bridge, _connection) = (null, null);
        }
        finally
        {
            _bridgeGate.Release();
        }

        if (bridge is not null)
        {
            try
            {
                await bridge.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _host.Logger.LogWarning("Could not unsubscribe the camera's topics: {Reason}", ex.Message);
            }
        }

        if (connection is not null)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    public PluginHealthReport GetHealth()
    {
        if (_configurationErrors.Count > 0)
        {
            return Report(
                PluginHealthStatus.NotConfigured,
                "Invalid configuration: " + string.Join(" ", _configurationErrors));
        }

        if (_feed is null)
        {
            return Report(PluginHealthStatus.NotConfigured, "This event source has not been configured yet.");
        }

        if (_bindingFailure is { } binding)
        {
            return Report(PluginHealthStatus.Degraded, $"Nothing is reaching the camera: {binding}.");
        }

        if (_motionFailure is { } motion)
        {
            return Report(PluginHealthStatus.Degraded, $"Motion is not reaching the camera: {motion}.");
        }

        if (_feedFailure is { } feed)
        {
            return Report(PluginHealthStatus.Degraded, $"Nothing is arriving from Frigate: {feed}.");
        }

        if (_connection is not null
            && MqttHealth.Problem(_connection, _feed.MqttHost, _feed.MqttPort, _feed.UseMqtt5) is { } problem)
        {
            return Report(PluginHealthStatus.Degraded, problem);
        }

        if (_feed is { SoundDetection: true } && _bridge?.Audio.Detection is false)
        {
            return Report(
                PluginHealthStatus.Degraded,
                "Detections arrive, but this camera's audio detection is off in Frigate, so no sounds will "
              + "be reported. Turn audio on for it there.");
        }

        if (_bridge is { HasHeardBroker: false })
        {
            return Report(
                PluginHealthStatus.Degraded,
                $"Connected to {_feed.MqttHost}:{_feed.MqttPort}, but nothing has arrived from Frigate yet — "
              + "not even the status it keeps published there.");
        }

        if (_bridge?.State.Online is false)
        {
            return Report(
                PluginHealthStatus.Degraded,
                $"The Frigate publishing to {_feed.MqttHost}:{_feed.MqttPort} reports itself offline, so "
              + "nothing new will be reported until it comes back.");
        }

        return Report(PluginHealthStatus.Healthy, null);

        static PluginHealthReport Report(PluginHealthStatus status, string? message)
            => new(status, message, DateTimeOffset.UtcNow);
    }

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (_feed is null)
        {
            return;
        }

        await DescribeCameraAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task SendDeviceCommandAsync(
        string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
        => throw new NotSupportedException(
            $"This plugin owns no devices, so it cannot deliver {commandName} to {deviceSourceId}.");

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None).ConfigureAwait(false);

    [LoggerMessage(Level = LogLevel.Information, Message = "Now reporting Frigate's view of {CameraName} onto it.")]
    private static partial void LogReportingCamera(ILogger logger, string cameraName);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Could not read the camera this source reports on: {Reason}")]
    private static partial void LogCameraReadFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "A background motion report failed.")]
    private static partial void LogBackgroundFailed(ILogger logger, Exception exception);
}
