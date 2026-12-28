using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Repairs;
using Reeve.Plugins.HomeConnect.Protocol;

namespace Reeve.Plugins.HomeConnect;

public sealed partial class HomeConnectPlugin : IInputPlugin
{
    internal const string SignInIssue = "SIGN_IN_REQUIRED";

    internal static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan LeaseRetryInterval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan FirstReconnectDelay = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan LongestReconnectDelay = TimeSpan.FromHours(1);
    internal static readonly TimeSpan StableAfter = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan ReleaseLimit = TimeSpan.FromSeconds(10);

    private readonly Guid _instanceId;
    private readonly IPluginHostServices _host;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly HomeConnectSettings? _settings;
    private readonly string? _problem;

    private HttpClient? _http;
    private HomeConnectTokens? _tokens;
    private HomeConnectClient? _api;
    private RequestBudget? _budget;
    private RequestLogStore? _requests;
    private SavedAppliances? _saved;
    private IPluginConnectionOwnership? _ownership;
    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private volatile Link _link = new(LinkStatus.Stopped, null);

    public HomeConnectPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        : this(instanceId, config, host, TimeProvider.System)
    {
    }

    internal HomeConnectPlugin(
        Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host, TimeProvider clock)
    {
        (_instanceId, _host, _logger, _clock) = (instanceId, host, host.Logger, clock);
        HomeConnectSettings.TryRead(config, out _settings, out _problem);
    }

    private string LeaseResource => $"home-connect:{_instanceId}";

    private enum LinkStatus
    {
        Stopped,
        NotPermitted,
        Connecting,
        Connected,
        Standby,
        Failed,
        SignInRequired,
    }

    private sealed record Link(LinkStatus Status, string? Message);

    private sealed class LeaseLostException : Exception;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_settings is not { } settings)
        {
            LogNotConfigured(_logger, _instanceId, _problem);
            return Task.CompletedTask;
        }

        if (_host.TryGet<IHttpEgress>() is not { } egress || _host.TryGet<ISettingsStoreAccess>() is not { } store)
        {
            _link = new Link(LinkStatus.NotPermitted, null);
            LogNotPermitted(_logger, _instanceId);
            return Task.CompletedTask;
        }

        _http = egress.CreateHttpClient(new PluginHttpClientOptions { Timeout = HttpTimeout });
        _budget = new RequestBudget(_clock);
        _tokens = new HomeConnectTokens(
            _instanceId, settings, new HomeConnectAuthorization(_http, settings.Region.Api, _clock), store, _clock, _logger);
        _requests = new RequestLogStore(_instanceId, store, _budget, _clock, _logger);
        _saved = new SavedAppliances(_instanceId, store, _clock, _logger);
        _api = new HomeConnectClient(_http, settings.Region.Api, _tokens, _budget);
        _ownership = _host.TryGet<IPluginConnectionOwnership>();
        _link = new Link(LinkStatus.Connecting, null);
        _runCts = new CancellationTokenSource();
        var stopping = _runCts.Token;
        _runTask = Task.Run(() => RunAsync(stopping), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task RunAsync(CancellationToken stopping)
    {
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var lease = await AcquireAsync(stopping).ConfigureAwait(false);
                if (_ownership is null || lease is not null)
                {
                    await HoldAsync(lease, stopping).ConfigureAwait(false);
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

    private async Task HoldAsync(IPluginConnectionLease? lease, CancellationToken stopping)
    {
        try
        {
            using var held = CancellationTokenSource.CreateLinkedTokenSource(stopping, lease?.Lost ?? CancellationToken.None);
            _link = new Link(LinkStatus.Connecting, null);
            await _requests!.LoadAsync(held.Token).ConfigureAwait(false);
            await KeepConnectedAsync(lease, held.Token).ConfigureAwait(false);
        }
        catch (LeaseLostException)
        {
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
        }
        finally
        {
            await SaveBeforeReleaseAsync(lease).ConfigureAwait(false);
            ForgetAppliances();
            await ReleaseAsync(lease).ConfigureAwait(false);
        }

        LogLeaseLost(_logger, _instanceId);
    }

    private async Task SaveBeforeReleaseAsync(IPluginConnectionLease? lease)
    {
        using var limit = new CancellationTokenSource(ReleaseLimit, _clock);
        await _saved!.SaveAsync(token => IsStillHeldAsync(lease, token), limit.Token).ConfigureAwait(false);
        try
        {
            if (await IsStillHeldAsync(lease, limit.Token).ConfigureAwait(false))
            {
                await _requests!.SaveAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task KeepConnectedAsync(IPluginConnectionLease? lease, CancellationToken held)
    {
        var failures = 0;
        while (!held.IsCancellationRequested)
        {
            var delay = FirstReconnectDelay;
            try
            {
                await ServeAsync(lease, held).ConfigureAwait(false);
            }
            catch (LeaseLostException)
            {
                throw;
            }
            catch (Exception ex)
            {
                held.ThrowIfCancellationRequested();
                failures = await ReportFailureAsync(ex, failures, lease, held).ConfigureAwait(false);
                delay = ReconnectDelay(failures);
                delay = ex is HomeConnectException { RetryAfter: { } wait } && wait > delay ? wait : delay;
            }

            _connectedSince = null;
            await PauseAsync(delay, held).ConfigureAwait(false);
            failures++;
        }
    }

    private async Task<int> ReportFailureAsync(
        Exception failure, int failures, IPluginConnectionLease? lease, CancellationToken held)
    {
        if (failure is HomeConnectException { Failure: HomeConnectFailure.SignInRequired })
        {
            await RequireSignInAsync(failure.Message, held).ConfigureAwait(false);
            await WaitForLeaseLossAsync(lease, held).ConfigureAwait(false);
        }

        if (_connectedSince is { } since && _clock.GetUtcNow() - since >= StableAfter)
        {
            failures = 0;
        }

        var reason = failure is HomeConnectException ? failure.Message : $"{failure.GetType().Name}: {failure.Message}";
        LogLinkFailed(_logger, reason);
        if (failures > 0 || _connectedSince is null)
        {
            _link = new Link(LinkStatus.Failed, reason);
            await MarkUnavailableAsync(held).ConfigureAwait(false);
        }

        return failures;
    }

    internal static TimeSpan ReconnectDelay(int failures)
        => failures >= 9
            ? LongestReconnectDelay
            : TimeSpan.FromTicks(Math.Min(FirstReconnectDelay.Ticks << failures, LongestReconnectDelay.Ticks));

    private async Task RequireSignInAsync(string reason, CancellationToken held)
    {
        _link = new Link(LinkStatus.SignInRequired, reason);
        LogSignInRequired(_logger, reason);
        await MarkUnavailableAsync(held).ConfigureAwait(false);
        await _host.IssueRegistry.RaiseIssueAsync(
            SignInIssue, IssueSeverity.Error, reason, "Edit the instance and sign in to Home Connect again.",
            cancellationToken: held).ConfigureAwait(false);
    }

    private async Task WaitForLeaseLossAsync(IPluginConnectionLease? lease, CancellationToken held)
    {
        while (await IsStillHeldAsync(lease, held).ConfigureAwait(false))
        {
            await Task.Delay(TickInterval, _clock, held).ConfigureAwait(false);
        }

        throw new LeaseLostException();
    }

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
        => Task.Delay(wait + (wait * (Random.Shared.NextDouble() / 2)), _clock, cancellationToken);

    public PluginHealthReport GetHealth()
    {
        var now = _clock.GetUtcNow();
        if (_settings is null)
        {
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, _problem, now);
        }

        var link = _link;
        return link.Status switch
        {
            LinkStatus.SignInRequired => new PluginHealthReport(PluginHealthStatus.Unhealthy, link.Message, now),
            LinkStatus.Failed => new PluginHealthReport(PluginHealthStatus.Degraded, link.Message, now),
            LinkStatus.NotPermitted => new PluginHealthReport(PluginHealthStatus.Degraded,
                "The plugin needs the permissions 'http.outbound', to reach Home Connect, and 'settings', to save the renewed sign-in.", now),
            LinkStatus.Standby => new PluginHealthReport(
                PluginHealthStatus.Healthy, "Another replica holds the connection to Home Connect.", now),
            LinkStatus.Stopped => new PluginHealthReport(PluginHealthStatus.Unknown, "The plugin is stopped.", now),
            _ when Overdue() is { } overdue => new PluginHealthReport(PluginHealthStatus.Degraded, overdue, now),
            _ when _tokens?.SaveFailed is true => new PluginHealthReport(PluginHealthStatus.Degraded,
                "The renewed Home Connect sign-in could not be saved. The plugin keeps trying.", now),
            _ when _saved?.SaveFailed is true => new PluginHealthReport(PluginHealthStatus.Degraded,
                "The alarms of the appliances could not be saved. The plugin keeps trying; if Reeve restarts before that, the last changes are lost.", now),
            _ when _saved?.EarlierUnreadable is true => new PluginHealthReport(PluginHealthStatus.Degraded,
                "The saved alarms were damaged. An alarm that began earlier is missing until the appliance reports it again, so an empty error does not mean that all is well.", now),
            LinkStatus.Connected => new PluginHealthReport(PluginHealthStatus.Healthy, ConnectedMessage(), now),
            _ => new PluginHealthReport(PluginHealthStatus.Healthy, "Connecting to Home Connect.", now),
        };
    }

    private string? Overdue()
    {
        var pausedUntil = _budget?.PausedUntil ?? default;
        var paused = pausedUntil - _clock.GetUtcNow() > TimeSpan.FromMinutes(2);
        if (_overdue == 0 && !paused)
        {
            return null;
        }

        var waiting = _overdue > 0
            ? $"{_overdue} appliance(s) still have to be read; the changes they report still arrive."
            : "Reading appliances has to wait; changes still arrive.";
        return paused
            ? $"The request limit of Home Connect is used up until {pausedUntil:u}. {waiting}"
            : waiting;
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
            await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        cts.Dispose();
        _link = new Link(LinkStatus.Stopped, null);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        Interlocked.Exchange(ref _http, null)?.Dispose();
        Interlocked.Exchange(ref _tokens, null)?.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Home Connect instance {InstanceId} does not start: {Reason}")]
    private static partial void LogNotConfigured(ILogger logger, Guid instanceId, string? reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Home Connect instance {InstanceId} does not start: it needs the permissions 'http.outbound' and 'settings'.")]
    private static partial void LogNotPermitted(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The connection to Home Connect failed: {Reason}")]
    private static partial void LogLinkFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Home Connect needs a new sign-in: {Reason}")]
    private static partial void LogSignInRequired(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "This replica no longer holds the Home Connect connection of instance {InstanceId}.")]
    private static partial void LogLeaseLost(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The Home Connect lease could not be acquired, so this replica waits and tries again: {Reason}")]
    private static partial void LogAcquireFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Releasing the Home Connect lease failed: {Reason}")]
    private static partial void LogReleaseFailed(ILogger logger, string reason);
}
