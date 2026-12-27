using System.Globalization;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Reolink.Api;

namespace Reeve.Plugins.Reolink;

public sealed partial class ReolinkPlugin : IInputPlugin, ICameraPlaneIngestSource
{
    internal const string FollowerNote = "follower: another replica holds the connection to the device";

    private const string SirenSuffix = "-siren";

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly Guid _instanceId;
    private readonly IPluginHostServices _host;
    private readonly ILogger _logger;
    private readonly IPluginConnectionOwnership? _ownership;
    private readonly ReolinkConfig? _config;
    private readonly string? _configError;

    private CancellationTokenSource? _lifetime;
    private Task? _worker;
    private ReolinkApiClient? _api;
    private IPluginConnectionLease? _lease;

    private volatile bool _started;
    private volatile bool _leader;
    private volatile bool _following;
    private volatile bool _described;
    private volatile bool _otherDeviceAnswers;
    private volatile string? _device;
    private volatile bool _describeNow;
    private volatile string? _unavailable;
    private volatile string? _problem;
    private volatile string? _notice;

    public ReolinkPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        _instanceId = instanceId;
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _logger = host.Logger;
        _ownership = host.TryGet<IPluginConnectionOwnership>();
        if (ReolinkConfig.TryRead(config, out var read, out var errors))
        {
            _config = read;
        }
        else
        {
            _configError = "Invalid Reolink configuration: " + string.Join(" ", errors);
        }
    }

    public TimeSpan DetectionInterval { get; init; } = Reeve.Contracts.CameraMotionReporting.RepeatEvery;

    public TimeSpan DescribeInterval { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan RetryInterval { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan RefusedLoginRetryInterval { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan FollowerRetryInterval { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan StopLimit { get; init; } = TimeSpan.FromSeconds(4);

    public TimeProvider Clock { get; init; } = TimeProvider.System;

    public bool SupportsTypedCommands => true;

    private string LeaseResourceId => $"reolink:{_instanceId}";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_config is null)
        {
            _logger.LogWarning("The Reolink configuration is invalid; the health of this instance names each field at fault.");
            return Task.CompletedTask;
        }

        if (_worker is not null)
        {
            return Task.CompletedTask;
        }

        if (_host.TryGet<IHttpEgress>() is not { } egress)
        {
            _unavailable = "this plugin is not granted outbound HTTP (http.outbound), so it cannot reach the device";
            _logger.LogWarning("The Reolink plugin is off: {Reason}.", _unavailable);
            return Task.CompletedTask;
        }

        var options = new PluginHttpClientOptions
        {
            Timeout = RequestTimeout,
            TrustedCertificates = _config.CertificateSha256 is { } thumbprint ? Pinned(_config.Host, thumbprint) : null,
        };
        var api = new ReolinkApiClient(
            egress.CreateHttpClient(options), _config.ApiEndpoint, _config.Username, _config.Password, Clock);
        _api = api;

        var lifetime = new CancellationTokenSource();
        _lifetime = lifetime;
        _started = true;
        _worker = Task.Run(() => RunAsync(api, lifetime.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private static Dictionary<string, PluginTrustedCertificate> Pinned(string host, string thumbprint)
    {
        var certificate = new PluginTrustedCertificate { Sha256Thumbprints = [thumbprint] };
        var pins = new Dictionary<string, PluginTrustedCertificate>(StringComparer.OrdinalIgnoreCase) { [host] = certificate };
        if (host.Contains(':'))
        {
            pins[$"[{host}]"] = certificate;
        }

        return pins;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _started = false;
        var (lifetime, worker, api) = (_lifetime, _worker, _api);
        (_lifetime, _worker, _api) = (null, null, null);
        if (lifetime is null)
        {
            return;
        }

        await lifetime.CancelAsync().ConfigureAwait(false);
        if (worker is not null && api is not null)
        {
            await StopWithinLimitAsync(worker, api, cancellationToken).ConfigureAwait(false);
            api.Dispose();
        }

        await ReleaseLeaseAsync().ConfigureAwait(false);
        lifetime.Dispose();
    }

    private async Task StopWithinLimitAsync(Task worker, ReolinkApiClient api, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(StopLimit);
        await using var abort = limit.Token.Register(api.Abort).ConfigureAwait(false);
        await worker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await LeaveDeviceAsync(api).ConfigureAwait(false);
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
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, $"The Reolink plugin is off: {unavailable}.", now);
        }

        if (!_started)
        {
            return new PluginHealthReport(PluginHealthStatus.Unknown, "Not started.", now);
        }

        if (!_leader)
        {
            return _following
                ? new PluginHealthReport(PluginHealthStatus.Healthy, FollowerNote, now)
                : new PluginHealthReport(PluginHealthStatus.Unknown, "Starting.", now);
        }

        if (_problem is { } problem)
        {
            return new PluginHealthReport(PluginHealthStatus.Degraded, problem, now);
        }

        if (!_described)
        {
            return new PluginHealthReport(PluginHealthStatus.Unknown, "Connecting to the device.", now);
        }

        return _notice is { } notice
            ? new PluginHealthReport(PluginHealthStatus.Degraded, notice, now)
            : new PluginHealthReport(PluginHealthStatus.Healthy, null, now);
    }

    public ValueTask<CameraPlaneIngest?> GetPlaneIngestAsync(
        string deviceSourceId, CancellationToken cancellationToken = default)
    {
        if (_config is null || Parse(deviceSourceId) is not (var device, var channel, false) || _otherDeviceAnswers)
        {
            return ValueTask.FromResult<CameraPlaneIngest?>(null);
        }

        if (_device is { } known && known != device)
        {
            _strangers[deviceSourceId] = true;
            return ValueTask.FromResult<CameraPlaneIngest?>(null);
        }

        return ValueTask.FromResult<CameraPlaneIngest?>(
            CameraPlaneIngest.Pull(_config.StreamAddress(channel), _config.Username, _config.Password));
    }

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (!_started)
        {
            return;
        }

        if (_leader || _ownership is null)
        {
            _describeNow = true;
            return;
        }

        await _ownership.TriggerResyncOnHolderAsync(LeaseResourceId, cancellationToken).ConfigureAwait(false);
    }

    private (string Device, int Channel, bool Siren)? Parse(string deviceSourceId)
    {
        var prefix = $"reolink-{_instanceId}-";
        if (!deviceSourceId.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var parts = deviceSourceId[prefix.Length..].Split("-ch", 2);
        if (parts.Length != 2)
        {
            return null;
        }

        var rest = parts[1].AsSpan();
        var siren = rest.EndsWith(SirenSuffix, StringComparison.Ordinal);
        var number = siren ? rest[..^SirenSuffix.Length] : rest;
        return int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var channel)
            ? (parts[0], channel, siren)
            : null;
    }

    private async Task RunAsync(ReolinkApiClient api, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                if (!await TryPromoteAsync(api, ct).ConfigureAwait(false))
                {
                    delay = FollowerRetryInterval * (1 + (Random.Shared.NextDouble() / 2));
                }
                else if (!await StillOwnsLeaseAsync(ct).ConfigureAwait(false))
                {
                    _logger.LogWarning("Lost the lease on the Reolink device; a peer takes over.");
                    _following = true;
                    await LeaveDeviceAsync(api).ConfigureAwait(false);
                    await ReleaseLeaseAsync().ConfigureAwait(false);
                    continue;
                }
                else
                {
                    await _work.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        delay = await TickAsync(api, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        _work.Release();
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _problem = $"The plugin failed unexpectedly ({ex.GetType().Name}) and tries again; the log has the reason.";
                _hostState = null;
                _logger.LogError(ex, "Unexpected failure in the Reolink loop; trying again.");
                delay = RetryInterval;
            }

            await Task.Delay(delay, Clock, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task<TimeSpan> TickAsync(ReolinkApiClient api, CancellationToken ct)
    {
        if (Clock.GetUtcNow() < _loginNotBefore)
        {
            return RetryInterval;
        }

        try
        {
            if (_describeNow || _hostState is null || Clock.GetUtcNow() >= _describeDue)
            {
                await DescribeAsync(api, ct).ConfigureAwait(false);
            }
            else
            {
                await PollDetectionsAsync(api, ct).ConfigureAwait(false);
            }

            await ReportStrangersOfflineAsync(ct).ConfigureAwait(false);
            _otherDeviceAnswers = false;
            if (_problem is not null)
            {
                _problem = null;
                _logger.LogInformation("The Reolink device answers again.");
            }

            return DetectionInterval;
        }
        catch (ReolinkApiException ex)
        {
            _otherDeviceAnswers |= ex is ReolinkIdentityException;
            var problem = ex is ReolinkIdentityException
                ? $"Nothing is sent, because {ex.Message}. Correct the address, or save the configuration again to use the new device."
                : $"The device is not reachable: {ex.Message}.";
            var known = _problem;
            _problem = problem;
            if (known != problem)
            {
                _logger.LogWarning("The Reolink device at {Host} is not reachable: {Reason}.", _config!.Host, ex.Message);
            }

            _hostState = null;
            if (ex is ReolinkLoginException { AccountRefused: true })
            {
                _loginNotBefore = Clock.GetUtcNow() + RefusedLoginRetryInterval;
            }

            await MarkAllOfflineAsync(ct).ConfigureAwait(false);
            return RetryInterval;
        }
    }

    private async Task<bool> TryPromoteAsync(ReolinkApiClient api, CancellationToken ct)
    {
        if (_leader)
        {
            return true;
        }

        if (_ownership is not null)
        {
            try
            {
                _lease = await _ownership.TryAcquireAsync(LeaseResourceId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Acquiring the lease on the Reolink device failed; retrying as a follower.");
                _lease = null;
            }

            if (_lease is null)
            {
                _following = true;
                return false;
            }
        }

        ForgetPublished();
        api.ForgetIdentity();
        _leader = true;
        _following = false;
        return true;
    }

    private async Task<bool> StillOwnsLeaseAsync(CancellationToken ct)
    {
        if (_lease is not { } lease)
        {
            return true;
        }

        try
        {
            return await lease.IsStillOwnedAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The lease probe threw; treating that as a lost lease.");
            return false;
        }
    }

    private async Task ReleaseLeaseAsync()
    {
        _leader = false;
        if (Interlocked.Exchange(ref _lease, null) is not { } lease)
        {
            return;
        }

        try
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Releasing the lease on the Reolink device threw.");
        }
    }

    private async Task LeaveDeviceAsync(ReolinkApiClient api)
    {
        _leader = false;
        await _work.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await LogoutQuietlyAsync(api).ConfigureAwait(false);
        }
        finally
        {
            _work.Release();
        }
    }

    private async Task LogoutQuietlyAsync(ReolinkApiClient api)
    {
        using var timeout = new CancellationTokenSource(RequestTimeout);
        try
        {
            await api.LogoutAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ReolinkApiException or HttpRequestException or OperationCanceledException)
        {
            LogLogoutFailed(_logger, ex.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Logging out of the Reolink device did not complete: {Reason}")]
    private static partial void LogLogoutFailed(ILogger logger, string reason);
}
