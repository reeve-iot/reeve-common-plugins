using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Plugins.RtspCamera;

public sealed partial class RtspCameraPlugin : IInputPlugin, ICameraPlaneIngestSource
{
    private readonly Guid _instanceId;
    private readonly IReadOnlyDictionary<string, string> _config;
    private readonly IPluginHostServices _host;

    private readonly SemaphoreSlim _loopGate = new(1, 1);
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;

    private CameraConfiguration? _camera;
    private string? _sourceId;
    private IReadOnlyList<string> _configurationErrors = Array.Empty<string>();

    private volatile bool _declared;

    public RtspCameraPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        => (_instanceId, _config, _host) = (instanceId, config, host);

    public TimeSpan ReconcileInterval { get; init; } = TimeSpan.FromSeconds(60);

    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    public Func<DateTimeOffset> UtcNow { get; init; } = () => DateTimeOffset.UtcNow;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!CameraConfiguration.TryRead(_config, out var camera, out var errors))
        {
            _configurationErrors = errors;
            foreach (var error in _configurationErrors)
            {
                _host.Logger.LogWarning("The camera configuration is invalid: {Error}", error);
            }

            return;
        }

        _configurationErrors = Array.Empty<string>();
        _camera = camera;
        _sourceId = camera.SourceId(_instanceId);
        _declared = false;
        SetUpPtz(camera);

        if (!PtzUnasked)
        {
            await _host.DeviceEvents.DeviceDiscoveredAsync(
                CameraCanonicalProjection.ToDiscovered(_sourceId, camera.CameraName, ptz: _ptzRange),
                cancellationToken).ConfigureAwait(false);
            _declared = true;
            await PublishCanonicalAsync(cancellationToken).ConfigureAwait(false);
        }

        await StartLoopAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task PublishCanonicalAsync(CancellationToken cancellationToken)
    {
        if (_sourceId is null || _camera is null || PtzUnasked)
        {
            return;
        }

        var canonical = CameraCanonicalProjection.ToCanonical(
            _sourceId, _camera.CameraName, online: true, AttachedState(), UtcNow(), PublishedPtz);

        await _host.DeviceEvents.DeviceStateChangedAsync(_sourceId, canonical, null, cancellationToken)
            .ConfigureAwait(false);
        await _host.DeviceEvents.DeviceAvailabilityChangedAsync(_sourceId, canonical.Online, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task StartLoopAsync(CancellationToken cancellationToken)
    {
        await _loopGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_loopTask is not null)
            {
                return;
            }

            var cts = new CancellationTokenSource();
            _loopCts = cts;
            _loopTask = Task.Run(() => TickForeverAsync(cts.Token), CancellationToken.None);
        }
        finally
        {
            _loopGate.Release();
        }
    }

    private async Task TickForeverAsync(CancellationToken cancellationToken)
    {
        if (_ptz is not null)
        {
            try
            {
                await RefreshAndPublishAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _host.Logger.LogWarning(ex, "The camera's first declaration did not complete; the next tick tries again.");
            }
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Delay(ReconcileInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await ExpireEventSourceIfStaleAsync(cancellationToken).ConfigureAwait(false);

                await RefreshAndPublishAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _host.Logger.LogWarning(ex, "The camera's periodic republish did not complete.");
            }
        }
    }

    private async Task RefreshAndPublishAsync(CancellationToken cancellationToken)
    {
        if (await RefreshPtzAsync(cancellationToken).ConfigureAwait(false))
        {
            _declared = false;
        }

        if (!_declared)
        {
            await RepublishAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await PublishCanonicalAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await StopLoopAsync().ConfigureAwait(false);
        ForgetEventSource();
        StopFollowingMove();
    }

    private async Task StopLoopAsync()
    {
        await _loopGate.WaitAsync().ConfigureAwait(false);
        CancellationTokenSource? cts;
        Task? task;
        try
        {
            (cts, task) = (_loopCts, _loopTask);
            (_loopCts, _loopTask) = (null, null);
        }
        finally
        {
            _loopGate.Release();
        }

        if (cts is null)
        {
            return;
        }

        await cts.CancelAsync().ConfigureAwait(false);
        if (task is not null)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        cts.Dispose();
    }

    public PluginHealthReport GetHealth()
    {
        if (_camera is null)
        {
            return Report(
                PluginHealthStatus.NotConfigured,
                _configurationErrors.Count > 0
                    ? "Invalid camera configuration: " + string.Join(" ", _configurationErrors)
                    : "The camera has not been configured yet.");
        }

        if (_ptzUnavailable is { } unavailable)
        {
            return Report(PluginHealthStatus.Degraded, $"Pan and tilt are off: {unavailable}.");
        }

        if (_ptzProblem is { } problem)
        {
            return Report(PluginHealthStatus.Degraded, $"Pan and tilt are not available: {problem}.");
        }

        return Report(PluginHealthStatus.Healthy, null);

        static PluginHealthReport Report(PluginHealthStatus status, string? message)
            => new(status, message, DateTimeOffset.UtcNow);
    }

    public Task SendDeviceCommandAsync(
        string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        throw new InvalidOperationException(
            $"Camera {deviceSourceId} takes canonical commands only, so command {commandName} was not sent.");

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _loopTask) is null)
        {
            return;
        }

        await RepublishAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopLoopAsync().ConfigureAwait(false);
        ForgetEventSource();
        StopFollowingMove();
    }
}
