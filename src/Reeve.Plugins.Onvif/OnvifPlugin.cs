using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Discovery;
using Reeve.Plugins.Onvif.Camera;
using Reeve.Plugins.Onvif.Discovery;
using Reeve.Plugins.Shared;
using Reeve.Plugins.Shared.Onvif;

namespace Reeve.Plugins.Onvif;

public sealed partial class OnvifPlugin
    : IInputPlugin, ICameraPlaneIngestSource, ICameraMediaSource, IDiscoveryProvider, IInstanceActionFlowProvider
{
    internal const string FollowerNote = "follower: another replica holds the connection to the camera";

    private const string NotRunning = "The ONVIF plugin is not running, so nothing was sent.";

    private readonly Guid _instanceId;
    private readonly IPluginHostServices _host;
    private readonly ILogger _logger;
    private readonly IPluginConnectionOwnership? _ownership;
    private readonly OnvifConfig? _config;
    private readonly string? _configError;
    private readonly CameraMemory _memory;

    private CancellationTokenSource? _lifetime;
    private Task? _worker;
    private HttpClient? _http;

    private volatile OnvifCameraClient? _client;
    private volatile CameraMedia? _media;
    private volatile CameraSession? _session;
    private volatile bool _following;
    private volatile string? _unavailable;

    public OnvifPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        _instanceId = instanceId;
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _logger = host.Logger;
        _ownership = host.TryGet<IPluginConnectionOwnership>();
        if (OnvifConfig.TryRead(config, out var read, out var errors))
        {
            _config = read;
        }
        else
        {
            _configError = "Invalid ONVIF configuration: " + string.Join(" ", errors);
        }

        _memory = new CameraMemory(host.TryGet<IObjectStorageAccess>()?.Storage, instanceId, _logger);
        InstanceActionFlows = [new RestartCameraFlow(RestartCameraAsync), new ReplaceCameraFlow(_memory)];
    }

    internal OnvifTimings Timings { get; init; } = new();

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    internal WsDiscovery Finder { get; init; } = new();

    public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows { get; }

    public bool SupportsTypedCommands => true;

    public string ProviderType => WsDiscovery.ProviderType;

    private string LeaseResourceId => $"onvif:{_instanceId}";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_config is null)
        {
            _logger.LogWarning("The ONVIF configuration is invalid; the health of this instance names each field at fault.");
            return Task.CompletedTask;
        }

        if (_worker is not null)
        {
            return Task.CompletedTask;
        }

        if (_host.TryGet<IHttpEgress>() is not { } egress)
        {
            _unavailable = "this plugin is not granted outbound HTTP (http.outbound), so it cannot reach the camera";
            _logger.LogWarning("The ONVIF plugin is off: {Reason}.", _unavailable);
            return Task.CompletedTask;
        }

        var http = egress.CreateHttpClient(new PluginHttpClientOptions { Timeout = Timings.Pull + (Timings.Request * 2) });
        var client = new OnvifCameraClient(
            new OnvifSoapClient(http, _config.Endpoint, Clock.GetUtcNow, answersHttpDigest: true), _config.Endpoint, Timings.Request);
        var signIn = new SignInPause(Clock, Timings.DoubtfulSignIn, Timings.RefusedSignIn);
        var media = new CameraMedia(client, _memory, signIn, _config.Endpoint, _config.Profile, http, _logger, Clock, Timings);
        var lifetime = new CancellationTokenSource();
        (_http, _client, _media, _lifetime) = (http, client, media, lifetime);
        _worker = Task.Run(() => RunAsync(_config, client, media, signIn, lifetime.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var (lifetime, worker, http) = (_lifetime, _worker, _http);
        (_lifetime, _worker, _http, _client, _media) = (null, null, null, null, null);
        if (lifetime is null)
        {
            return;
        }

        await lifetime.CancelAsync().ConfigureAwait(false);
        if (worker is not null)
        {
            await worker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        http?.Dispose();
        lifetime.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None).ConfigureAwait(false);

    public PluginHealthReport GetHealth()
    {
        var now = Clock.GetUtcNow();
        if (_config is null)
        {
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, _configError, now);
        }

        if (_unavailable is { } unavailable)
        {
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, $"The ONVIF plugin is off: {unavailable}.", now);
        }

        if (_client is null)
        {
            return new PluginHealthReport(PluginHealthStatus.Unknown, "Not started.", now);
        }

        if (_session is { } session)
        {
            return session.GetHealth(now);
        }

        return _following
            ? new PluginHealthReport(PluginHealthStatus.Healthy, FollowerNote, now)
            : new PluginHealthReport(PluginHealthStatus.Unknown, "Starting.", now);
    }

    public async ValueTask<CameraPlaneIngest?> GetPlaneIngestAsync(string deviceSourceId, CancellationToken cancellationToken = default) =>
        IsCamera(deviceSourceId) && _media is { } media ? await media.StreamAsync(cancellationToken).ConfigureAwait(false) : null;

    public async ValueTask<CameraMediaOrigin?> GetMediaOriginAsync(string deviceSourceId, CancellationToken cancellationToken = default) =>
        IsCamera(deviceSourceId) && _media is { } media ? await media.StillAsync(cancellationToken).ConfigureAwait(false) : null;

    private bool IsCamera(string deviceSourceId) => deviceSourceId == OnvifCanonical.CameraId(_instanceId);

    public Task<IReadOnlyList<DiscoveredCandidate>> DiscoverAsync(CancellationToken ct) =>
        Finder.FindAsync(_config?.Endpoint.Host, ct);

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (_client is null)
        {
            return;
        }

        if (_session is { } session)
        {
            session.Resync();
            return;
        }

        if (_ownership is not null)
        {
            await _ownership.TriggerResyncOnHolderAsync(LeaseResourceId, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task SendDeviceCommandAsync(
        string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        throw new InvalidOperationException(
            $"ONVIF device {deviceSourceId} takes canonical commands only, so command {commandName} was not sent.");

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        if (_client is null)
        {
            throw new InvalidOperationException(NotRunning);
        }

        if (!deviceSourceId.StartsWith(OnvifCanonical.CameraId(_instanceId), StringComparison.Ordinal))
        {
            throw new ArgumentException($"This plugin does not own {deviceSourceId}.");
        }

        if (_session is { } session)
        {
            await session.ExecuteAsync(deviceSourceId, command, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_ownership is null)
        {
            throw new InvalidOperationException("The ONVIF plugin is still starting, so nothing was sent. Send the command again.");
        }

        await HolderCommand.SendAsync(
            ct => _ownership.SendDeviceCommandToHolderAsync(LeaseResourceId, deviceSourceId, command, ct),
            "the ONVIF camera", "the command", cancellationToken).ConfigureAwait(false);
    }

    private async Task RestartCameraAsync(CancellationToken cancellationToken)
    {
        var client = _client ?? throw new InvalidOperationException(NotRunning);
        CameraMatch match;
        try
        {
            match = await _memory.MatchAsync(client, cancellationToken).ConfigureAwait(false);
        }
        catch (OnvifUnansweredException ex)
        {
            throw new InvalidOperationException($"It did not answer the question for its serial number, so nothing was sent: {ex.Message}.", ex);
        }

        if (match == CameraMatch.Another)
        {
            throw new InvalidOperationException("Another camera answers at this address, so nothing was sent.");
        }

        await client.RestartAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RunAsync(
        OnvifConfig config, OnvifCameraClient client, CameraMedia media, SignInPause signIn, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var lease = await AcquireAsync(ct).ConfigureAwait(false);
                if (lease is not null || _ownership is null)
                {
                    await HoldAsync(config, client, media, signIn, lease, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "Unexpected failure in the ONVIF plugin; trying again.");
            }
            catch (OperationCanceledException)
            {
                return;
            }

            _following = _ownership is not null;
            await Task.Delay(Timings.LeaseRetry * (1 + (Random.Shared.NextDouble() / 2)), Clock, ct)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task<IPluginConnectionLease?> AcquireAsync(CancellationToken ct)
    {
        if (_ownership is null)
        {
            return null;
        }

        try
        {
            return await _ownership.TryAcquireAsync(LeaseResourceId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Acquiring the lease on the ONVIF camera failed; retrying as a follower.");
            return null;
        }
    }

    private async Task HoldAsync(
        OnvifConfig config, OnvifCameraClient client, CameraMedia media, SignInPause signIn, IPluginConnectionLease? lease,
        CancellationToken ct)
    {
        try
        {
            using var held = CancellationTokenSource.CreateLinkedTokenSource(ct, lease?.Lost ?? CancellationToken.None);
            var session = new CameraSession(
                _instanceId, config.Profile, client, _memory, media, signIn, _host.DeviceEvents, _logger, Clock, Timings);
            _session = session;
            await session.RunAsync(lease, held.Token).ConfigureAwait(false);
        }
        finally
        {
            _session = null;
            if (lease is not null)
            {
                await ReleaseAsync(lease).ConfigureAwait(false);
            }
        }

        if (!ct.IsCancellationRequested)
        {
            LogLeaseLost(_logger);
        }
    }

    private async Task ReleaseAsync(IPluginConnectionLease lease)
    {
        try
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogReleaseFailed(_logger, ex.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Lost the lease on the ONVIF camera; a peer takes over.")]
    private static partial void LogLeaseLost(ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Releasing the lease on the ONVIF camera failed: {Reason}")]
    private static partial void LogReleaseFailed(ILogger logger, string reason);
}
