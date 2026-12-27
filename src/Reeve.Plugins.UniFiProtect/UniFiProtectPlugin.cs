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

    private ProtectConfiguration? _configuration;
    private IReadOnlyList<string> _configurationErrors = [];
    private ProtectApiClient? _api;
    private IPluginConnectionOwnership? _ownership;
    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private volatile Link _link = new(LinkStatus.Stopped, null);

    public UniFiProtectPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        (_instanceId, _config, _host, _logger) = (instanceId, config, host, host.Logger);
        _events = new ProtectEventTracker(Clock);
    }

    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan LeaseRetryInterval { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan LeaseProbeInterval { get; init; } = TimeSpan.FromSeconds(15);

    private static TimeProvider Clock => TimeProvider.System;

    private string LeaseResource => $"unifi-protect:{_instanceId}";

    private enum LinkStatus
    {
        Stopped,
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
        if (_host.TryGet<IHttpEgress>() is not { } egress)
        {
            _logger.LogWarning(
                "UniFi Protect instance {InstanceId} is not granted 'http.outbound', so it cannot reach the console.",
                _instanceId);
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
            TrustedCertificates = configuration.PinnedCertSha256 is { } pin
                ? new Dictionary<string, PluginTrustedCertificate>(StringComparer.OrdinalIgnoreCase)
                {
                    [configuration.BaseUri.Host] = new PluginTrustedCertificate { Sha256Thumbprints = [pin] },
                }
                : null,
        };

    private async Task RunAsync(ProtectConfiguration configuration, CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            var wait = ReconnectDelay;
            try
            {
                await using var lease = await AcquireAsync(stopping).ConfigureAwait(false);
                if (_ownership is not null && lease is null)
                {
                    _link = new Link(LinkStatus.Standby, null);
                    wait = LeaseRetryInterval;
                }
                else
                {
                    await ServeHeldAsync(configuration, lease, stopping).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (LeaseLostException)
            {
                _link = new Link(LinkStatus.Standby, null);
                LogLeaseLost(_logger, configuration.BaseUri.Authority);
            }
            catch (Exception ex)
            {
                _link = new Link(LinkStatus.Failed, ex is ProtectApiException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}");
                LogLinkFailed(_logger, configuration.BaseUri.Authority, _link.Message);
            }

            try
            {
                await Task.Delay(Jittered(wait), stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<IPluginConnectionLease?> AcquireAsync(CancellationToken stopping)
        => _ownership is { } ownership
            ? await ownership.TryAcquireAsync(LeaseResource, stopping).ConfigureAwait(false)
            : null;

    private async Task ServeHeldAsync(
        ProtectConfiguration configuration, IPluginConnectionLease? lease, CancellationToken stopping)
    {
        try
        {
            await ServeAsync(configuration, lease, stopping).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not LeaseLostException)
        {
            await MarkOfflineAsync(stopping).ConfigureAwait(false);
            throw;
        }
    }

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

        if (_api is null)
        {
            return new PluginHealthReport(
                PluginHealthStatus.Degraded,
                "The 'http.outbound' permission is not granted, so the console cannot be reached.",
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
    private static partial void LogLinkFailed(ILogger logger, string console, string? reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "This replica no longer holds the connection to the UniFi Protect console at {Console}.")]
    private static partial void LogLeaseLost(ILogger logger, string console);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Stopping the UniFi Protect link ended with: {Reason}")]
    private static partial void LogStopFault(ILogger logger, string reason);
}
