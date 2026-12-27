using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.UniFiProtect.Protocol;

namespace Reeve.Plugins.UniFiProtect;

public sealed partial class UniFiProtectPlugin : IInputPlugin
{
    private readonly Guid _instanceId;
    private readonly IReadOnlyDictionary<string, string> _config;
    private readonly IPluginHostServices _host;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;

    private ProtectConfiguration? _configuration;
    private IReadOnlyList<string> _configurationErrors = [];
    private ProtectApiClient? _api;
    private IPluginConnectionOwnership? _ownership;
    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private volatile Link _link = new(LinkStatus.Stopped, null);

    public UniFiProtectPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        : this(instanceId, config, host, TimeProvider.System)
    {
    }

    internal UniFiProtectPlugin(
        Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host, TimeProvider clock)
    {
        (_instanceId, _config, _host, _logger, _clock) = (instanceId, config, host, host.Logger, clock);
        _events = new ProtectEventTracker(clock);
    }

    internal static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(10);

    internal static readonly TimeSpan LeaseRetryInterval = TimeSpan.FromSeconds(10);

    internal static readonly TimeSpan LeaseProbeInterval = TimeSpan.FromSeconds(15);

    private string LeaseResource => $"unifi-protect:{_instanceId}";

    private enum LinkStatus
    {
        Stopped,
        NotPermitted,
        Connecting,
        Connected,
        Standby,
        Failed,
    }

    private sealed record Link(LinkStatus Status, string? Message);

    private sealed class LeaseLostException : Exception;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!ProtectConfiguration.TryRead(_config, out var configuration, out var errors))
        {
            _configurationErrors = errors;
            foreach (var error in errors)
            {
                _logger.LogWarning("The UniFi Protect configuration is invalid: {Error}", error);
            }

            return Task.CompletedTask;
        }

        _configuration = configuration;
        if (configuration.PinnedCertSha256 is not null)
        {
            LogPinDoesNotReachMedia(_logger, configuration.BaseUri.Authority);
        }

        if (_host.TryGet<IHttpEgress>() is not { } egress)
        {
            _logger.LogWarning(
                "UniFi Protect instance {InstanceId} is not granted 'http.outbound', so it cannot reach the console.",
                _instanceId);
            _link = new Link(LinkStatus.NotPermitted, null);
            return Task.CompletedTask;
        }

        _api = new ProtectApiClient(egress.CreateHttpClient(HttpOptions(configuration)), configuration);
        _ownership = _host.TryGet<IPluginConnectionOwnership>();
        _link = new Link(LinkStatus.Connecting, null);
        _runCts = new CancellationTokenSource();
        var stopping = _runCts.Token;
        _runTask = Task.Run(() => RunAsync(configuration, stopping), CancellationToken.None);
        return Task.CompletedTask;
    }

    private static PluginHttpClientOptions HttpOptions(ProtectConfiguration configuration)
        => new()
        {
            Timeout = TimeSpan.FromSeconds(10),
            TrustedCertificates = configuration.PinnedCertSha256 is { } pin ? Pinned(configuration.BaseUri, pin) : null,
        };

    private static Dictionary<string, PluginTrustedCertificate> Pinned(Uri console, string pin)
    {
        var trusted = new PluginTrustedCertificate { Sha256Thumbprints = [pin] };
        return new Dictionary<string, PluginTrustedCertificate>(StringComparer.OrdinalIgnoreCase)
        {
            [console.Host] = trusted,
            [console.IdnHost] = trusted,
        };
    }

    private async Task RunAsync(ProtectConfiguration configuration, CancellationToken stopping)
    {
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var lease = await AcquireAsync(stopping).ConfigureAwait(false);
                if (_ownership is null || lease is not null)
                {
                    await HoldAsync(configuration, lease, stopping).ConfigureAwait(false);
                }

                _link = new Link(LinkStatus.Standby, null);
                await PauseAsync(LeaseRetryInterval, stopping).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    private async Task<IPluginConnectionLease?> AcquireAsync(CancellationToken stopping)
    {
        if (_ownership is not { } ownership)
        {
            return null;
        }

        try
        {
            return await ownership.TryAcquireAsync(LeaseResource, stopping).ConfigureAwait(false);
        }
        catch (Exception ex) when (!stopping.IsCancellationRequested)
        {
            LogAcquireFailed(_logger, ex.Message);
            return null;
        }
    }

    private async Task HoldAsync(
        ProtectConfiguration configuration, IPluginConnectionLease? lease, CancellationToken stopping)
    {
        try
        {
            using var held = CancellationTokenSource.CreateLinkedTokenSource(stopping, lease?.Lost ?? CancellationToken.None);
            while (await ServeOnceAsync(configuration, lease, held.Token).ConfigureAwait(false))
            {
                await PauseAsync(ReconnectDelay, held.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
        }
        finally
        {
            await ReleaseAsync(lease).ConfigureAwait(false);
        }

        _events.ForgetMotion();
        _reportedOnline.Clear();
        LogLeaseLost(_logger, configuration.BaseUri.Authority);
    }

    private async Task<bool> ServeOnceAsync(
        ProtectConfiguration configuration, IPluginConnectionLease? lease, CancellationToken held)
    {
        try
        {
            await ServeAsync(configuration, lease, held).ConfigureAwait(false);
            return true;
        }
        catch (LeaseLostException)
        {
            return false;
        }
        catch (Exception ex)
        {
            held.ThrowIfCancellationRequested();
            if (!await IsStillHeldAsync(lease, held).ConfigureAwait(false))
            {
                return false;
            }

            var reason = FailureReason(configuration, ex);
            _link = new Link(LinkStatus.Failed, reason);
            LogLinkFailed(_logger, ex, configuration.BaseUri.Authority, reason);
            await MarkUnavailableAsync(held).ConfigureAwait(false);
            return true;
        }
    }

    private static string FailureReason(ProtectConfiguration configuration, Exception failure) =>
        failure is ProtectApiException
            ? failure.Message
            : $"The connection to the console at {configuration.BaseUri.Authority} was given up after an unexpected "
              + "error. The log of the plugin says what it was.";

    private static async Task<bool> IsStillHeldAsync(IPluginConnectionLease? lease, CancellationToken held)
    {
        if (lease is null)
        {
            return true;
        }

        try
        {
            return await lease.IsStillOwnedAsync(held).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private async Task ReleaseAsync(IPluginConnectionLease? lease)
    {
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
            LogReleaseFailed(_logger, ex.Message);
        }
    }

    private Task PauseAsync(TimeSpan wait, CancellationToken cancellationToken)
        => Task.Delay(Jittered(wait), _clock, cancellationToken);

    private static TimeSpan Jittered(TimeSpan wait)
        => wait + TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * wait.TotalMilliseconds / 2);

    public PluginHealthReport GetHealth()
    {
        var now = DateTimeOffset.UtcNow;
        if (_configuration is not { } configuration)
        {
            return new PluginHealthReport(
                PluginHealthStatus.NotConfigured,
                _configurationErrors.Count > 0
                    ? "Invalid UniFi Protect configuration: " + string.Join(" ", _configurationErrors)
                    : "The console has not been configured yet.",
                now);
        }

        var link = _link;
        var console = configuration.BaseUri.Authority;
        return link.Status switch
        {
            LinkStatus.Connected => new PluginHealthReport(PluginHealthStatus.Healthy, link.Message, now),
            LinkStatus.Standby => new PluginHealthReport(
                PluginHealthStatus.Healthy, $"Another replica holds the connection to the console at {console}.", now),
            LinkStatus.Failed => new PluginHealthReport(PluginHealthStatus.Degraded, link.Message, now),
            LinkStatus.NotPermitted => new PluginHealthReport(
                PluginHealthStatus.Degraded,
                "The 'http.outbound' permission is not granted, so the console cannot be reached.",
                now),
            LinkStatus.Stopped => new PluginHealthReport(PluginHealthStatus.Unknown, "The plugin is stopped.", now),
            _ => new PluginHealthReport(PluginHealthStatus.Healthy, $"Connecting to the console at {console}.", now),
        };
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var (cts, task) = (_runCts, _runTask);
        (_runCts, _runTask) = (null, null);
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
            catch (Exception ex)
            {
                LogStopFault(_logger, ex.Message);
            }
        }

        cts.Dispose();
        _link = new Link(LinkStatus.Stopped, null);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        Interlocked.Exchange(ref _api, null)?.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The link to the UniFi Protect console at {Console} failed: {Reason}")]
    private static partial void LogLinkFailed(ILogger logger, Exception exception, string console, string? reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "This replica no longer holds the connection to the UniFi Protect console at {Console}.")]
    private static partial void LogLeaseLost(ILogger logger, string console);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The console connection lease could not be acquired, so this replica waits and tries again: {Reason}")]
    private static partial void LogAcquireFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Releasing the console connection lease failed: {Reason}")]
    private static partial void LogReleaseFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The console at {Console} is trusted by its pinned certificate, and the pin covers this plugin only. Reeve's media plane and its snapshot proxy check the certificate themselves and refuse a self-signed one, so the cameras have no picture until the console serves a certificate they trust.")]
    private static partial void LogPinDoesNotReachMedia(ILogger logger, string console);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Stopping the UniFi Protect link ended with: {Reason}")]
    private static partial void LogStopFault(ILogger logger, string reason);
}
