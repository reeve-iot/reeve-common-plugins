using System.Net.Sockets;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Nut.Canonical;
using Reeve.Plugins.Nut.Protocol;

namespace Reeve.Plugins.Nut;

internal sealed partial class NutPlugin : IInputPlugin
{
    internal const string FollowerNote = "follower — another replica holds the UPS connection";

    internal const string WaitingNote = "Waiting for the previous run's worker to finish.";

    private const double BackoffJitter = 0.5;

    private readonly Guid instanceId;
    private readonly IPluginHostServices host;
    private readonly ILogger logger;
    private readonly IPluginConnectionOwnership? ownership;
    private readonly NutConfig? config;
    private readonly string? configError;
    private readonly Lock healthGate = new();

    private CancellationTokenSource? lifetimeCts;
    private Task? workerTask;

    private Task? abandonedWorker;

    private Task? predecessor;
    private Action<AssemblyLoadContext>? unloadHandler;

    private IPluginConnectionLease? lease;
    private INutConnection? connection;

    private IReadOnlySet<string>? announcedKeys;
    private bool? online;
    private bool upsSeen;
    private bool noPowerWarned;
    private bool publishFailing;

    private DateTimeOffset leaderSince;
    private DateTimeOffset? lastSuccessfulPoll;
    private string? notConfiguredReason;
    private string? pollCondition;
    private string? powerCondition;
    private string? lastError;

    private volatile bool started;
    private volatile bool isLeader;
    private volatile bool following;

    private volatile string? pendingNote;

    public NutPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        this.instanceId = instanceId;
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        this.logger = host.Logger;

        this.ownership = host.TryGet<IPluginConnectionOwnership>();

        try
        {
            this.config = NutConfig.Parse(config, logger);
        }
        catch (ArgumentException ex)
        {
            this.configError = ex.Message;
        }

        ConnectionFactory = async (c, ct) =>
            await NutTcpConnection.ConnectAsync(c.ConnectHost, c.Port, RequestTimeout, ct).ConfigureAwait(false);
    }

    internal NutConfig? Config => config;

    internal Func<NutConfig, CancellationToken, Task<INutConnection>> ConnectionFactory { get; set; }

    internal TimeSpan? PollIntervalOverride { get; set; }

    internal TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(5);

    internal TimeSpan FollowerRetryInterval { get; set; } = TimeSpan.FromSeconds(15);

    internal TimeSpan ReconnectBackoffMin { get; set; } = TimeSpan.FromSeconds(2);

    internal TimeSpan ReconnectBackoffMax { get; set; } = TimeSpan.FromSeconds(60);

    internal TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(10);

    private TimeSpan PollInterval => PollIntervalOverride ?? config!.PollInterval;

    private string FriendlyName => $"UPS {config!.UpsName}";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (config is null)
        {
            LogNotConfigured(logger, instanceId, configError);
            return Task.CompletedTask;
        }

        if (workerTask is not null)
        {
            return Task.CompletedTask;
        }

        LogStarting(logger, instanceId, config.SourceId);

        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var previous = abandonedWorker;
        abandonedWorker = null;
        predecessor = previous;
        lifetimeCts = cts;
        pendingNote = previous is null ? "Starting." : WaitingNote;
        started = true;

        var context = AssemblyLoadContext.GetLoadContext(typeof(NutPlugin).Assembly);
        if (context is not null)
        {
            unloadHandler = _ => CancelQuietly(cts);
            context.Unloading += unloadHandler;
        }

        var token = cts.Token;
        workerTask = Task.Run(async () =>
        {
            if (previous is not null)
            {
                await previous.WaitAsync(token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            if (token.IsCancellationRequested)
            {
                return;
            }

            following = false;
            lock (healthGate)
            {
                notConfiguredReason = null;
            }

            pendingNote = null;
            await RunAsync(token).ConfigureAwait(false);
        }, CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        started = false;

        if (lifetimeCts is not null)
        {
            await lifetimeCts.CancelAsync().ConfigureAwait(false);
        }

        if (workerTask is not null)
        {
            try
            {
                await workerTask.WaitAsync(StopTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                logger.LogWarning("The NUT plugin worker did not finish within the timeout; releasing resources anyway.");
            }

            abandonedWorker = (workerTask.IsCompleted, predecessor) switch
            {
                (false, { IsCompleted: false } p) => Task.WhenAll(workerTask, p),
                (false, _) => workerTask,
                (true, { IsCompleted: false } p) => p,
                _ => null,
            };
            predecessor = null;
            workerTask = null;
        }

        await TeardownAsync().ConfigureAwait(false);
        Interlocked.Exchange(ref lifetimeCts, null)?.Dispose();
    }

    public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The NUT plugin is read-only.");

    public PluginHealthReport GetHealth()
    {
        var now = DateTimeOffset.UtcNow;

        if (config is null)
        {
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, configError, now);
        }

        if (!started)
        {
            return new PluginHealthReport(PluginHealthStatus.Unknown, "Not started.", now);
        }

        if (pendingNote is { } note)
        {
            return new PluginHealthReport(PluginHealthStatus.Unknown, note, now);
        }

        if (!isLeader)
        {
            return following
                ? new PluginHealthReport(PluginHealthStatus.Healthy, FollowerNote, now)
                : new PluginHealthReport(PluginHealthStatus.Unknown, "Starting.", now);
        }

        lock (healthGate)
        {
            if (notConfiguredReason is not null)
            {
                return new PluginHealthReport(PluginHealthStatus.NotConfigured, notConfiguredReason, now);
            }

            if (pollCondition is not null)
            {
                return new PluginHealthReport(PluginHealthStatus.Degraded, pollCondition, now);
            }

            var since = lastSuccessfulPoll is { } last && last > leaderSince ? last : leaderSince;
            var age = now - since;
            if (age > PollInterval * 3)
            {
                var detail = lastError is null ? string.Empty : $" Last error: {lastError}";
                return new PluginHealthReport(PluginHealthStatus.Degraded,
                    $"No successful poll of the UPS for {age.TotalSeconds:0} s.{detail}", now);
            }

            if (powerCondition is not null)
            {
                return new PluginHealthReport(PluginHealthStatus.Degraded, powerCondition, now);
            }
        }

        return new PluginHealthReport(PluginHealthStatus.Healthy, null, now);
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None).ConfigureAwait(false);

    private async Task RunAsync(CancellationToken ct)
    {
        var attempt = 0;
        upsSeen = false;

        while (!ct.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                if (!await TryPromoteAsync(ct).ConfigureAwait(false))
                {
                    delay = Jitter(FollowerRetryInterval, 0.5);
                }
                else if (!await StillOwnsLeaseAsync(ct).ConfigureAwait(false))
                {
                    logger.LogWarning("Lost the UPS connection lease; closing the connection so a peer can take over.");
                    await StepDownAsync().ConfigureAwait(false);
                    continue;
                }
                else if (connection is null && !await ConnectAsync(ct).ConfigureAwait(false))
                {
                    delay = Backoff(ReconnectBackoffMax);
                }
                else
                {
                    delay = await PollAsync(ct).ConfigureAwait(false) ? Reset(ref attempt) : NextBackoff(ref attempt);
                }
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                await OnConnectionFaultAsync(ex, ct).ConfigureAwait(false);
                delay = NextBackoff(ref attempt);
            }

            await Task.Delay(delay, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await DisposeConnectionAsync().ConfigureAwait(false);
        await ReleaseLeaseAsync().ConfigureAwait(false);

        TimeSpan Reset(ref int a)
        {
            a = 0;
            return PollInterval;
        }
    }

    private async Task<bool> ConnectAsync(CancellationToken ct)
    {
        var opened = await ConnectionFactory(config!, ct).ConfigureAwait(false);
        connection = opened;

        var names = await opened.ListUpsAsync(ct).ConfigureAwait(false);
        if (names.Contains(config!.UpsName, StringComparer.Ordinal))
        {
            upsSeen = true;
            lock (healthGate)
            {
                notConfiguredReason = null;
            }

            return true;
        }

        var listed = DescribeNames(names);
        var message = $"upsd at {config.Endpoint} does not list a UPS named '{config.UpsName}'. It lists: {listed}.";
        logger.LogWarning("{Message}", message);
        lock (healthGate)
        {
            if (upsSeen)
            {
                pollCondition = message;
            }
            else
            {
                notConfiguredReason = message;
            }
        }

        await DisposeConnectionAsync().ConfigureAwait(false);
        await MarkOfflineAsync(ct).ConfigureAwait(false);
        return false;
    }

    private async Task<bool> PollAsync(CancellationToken ct)
    {
        IReadOnlyDictionary<string, string> vars;
        try
        {
            vars = await connection!.ListVarsAsync(config!.UpsName, ct).ConfigureAwait(false);
        }
        catch (NutErrorException ex) when (ex.Code is "DATA-STALE" or "DRIVER-NOT-CONNECTED")
        {
            SetPollCondition($"upsd reports {ex.Code} for '{config!.UpsName}': its driver has no fresh data.");
            await MarkOfflineAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (NutErrorException ex) when (ex.Code is "UNKNOWN-UPS")
        {
            logger.LogWarning("upsd no longer knows UPS '{UpsName}'; reconnecting.", config!.UpsName);
            SetPollCondition($"upsd no longer knows UPS '{config.UpsName}'.");
            await DisposeConnectionAsync().ConfigureAwait(false);
            await MarkOfflineAsync(ct).ConfigureAwait(false);
            return false;
        }
        catch (NutErrorException ex)
        {
            logger.LogWarning("upsd answered LIST VAR with ERR {Code}; retrying on the next poll.", ex.Code);
            lock (healthGate)
            {
                lastError = ex.Message;
            }

            return true;
        }

        try
        {
            await PublishAsync(vars, ct).ConfigureAwait(false);
            if (publishFailing)
            {
                publishFailing = false;
                logger.LogInformation("Publishing UPS readings works again.");
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (!publishFailing)
            {
                publishFailing = true;
                logger.LogWarning(ex, "Publishing the UPS reading failed; retrying on every poll until it works.");
            }
            else
            {
                LogPublishFailedAgain(logger, ex.Message);
            }

            lock (healthGate)
            {
                lastError = $"Publishing the reading failed: {ex.Message}";
            }
        }

        return true;
    }

    private async Task PublishAsync(IReadOnlyDictionary<string, string> vars, CancellationToken ct)
    {
        var sourceId = config!.SourceId;
        var keys = NutSensorMapper.SupportedKeys(vars, config.NominalPowerWatts);

        if (announcedKeys is null || !announcedKeys.SetEquals(keys))
        {
            await host.DeviceEvents
                .DeviceDiscoveredAsync(NutSensorMapper.Describe(sourceId, FriendlyName, keys), ct)
                .ConfigureAwait(false);
            announcedKeys = keys;
        }

        var now = DateTimeOffset.UtcNow;
        var reading = NutSensorMapper.Map(DeviceIdFor(sourceId), sourceId, FriendlyName, vars, config.NominalPowerWatts, now);
        await host.DeviceEvents.DeviceStateChangedAsync(sourceId, reading.State, rawVendorPayload: null, ct)
            .ConfigureAwait(false);

        if (online != true)
        {
            await host.DeviceEvents.DeviceAvailabilityChangedAsync(sourceId, true, ct).ConfigureAwait(false);
            online = true;
        }

        var noPower = reading.PowerSource == NutPowerSource.None
            ? NutSensorMapper.MissingPowerSource(vars, config.NominalPowerWatts)
            : null;
        if (noPower is not null && !noPowerWarned)
        {
            noPowerWarned = true;
            logger.LogWarning("{Message}", noPower);
        }

        lock (healthGate)
        {
            lastSuccessfulPoll = now;
            pollCondition = null;
            lastError = null;
            powerCondition = noPower;
        }
    }

    private async Task OnConnectionFaultAsync(Exception ex, CancellationToken ct)
    {
        if (ex is IOException or SocketException or TimeoutException or NutProtocolException or NutErrorException)
        {
            logger.LogWarning("The upsd connection failed: {Reason} Reconnecting with backoff.", ex.Message);
        }
        else
        {
            logger.LogError(ex, "Unexpected failure in the NUT poll loop; reconnecting with backoff.");
        }

        lock (healthGate)
        {
            lastError = ex.Message;
        }

        await DisposeConnectionAsync().ConfigureAwait(false);
        if (isLeader)
        {
            await MarkOfflineAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task MarkOfflineAsync(CancellationToken ct)
    {
        if (online == false)
        {
            return;
        }

        online = false;
        try
        {
            await host.DeviceEvents.DeviceAvailabilityChangedAsync(config!.SourceId, false, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not mark the UPS offline.");
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void SetPollCondition(string message)
    {
        lock (healthGate)
        {
            pollCondition = message;
            lastError = message;
        }
    }

    private async Task<bool> TryPromoteAsync(CancellationToken ct)
    {
        if (isLeader)
        {
            return true;
        }

        if (ownership is not null)
        {
            try
            {
                lease = await ownership.TryAcquireAsync(config!.LeaseResourceId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Acquiring the UPS connection lease failed; retrying as a follower.");
                lease = null;
            }

            if (lease is null)
            {
                following = true;
                return false;
            }
        }

        announcedKeys = null;
        online = null;
        noPowerWarned = false;
        publishFailing = false;
        lock (healthGate)
        {
            leaderSince = DateTimeOffset.UtcNow;
            pollCondition = null;
            powerCondition = null;
            lastError = null;
        }

        isLeader = true;
        following = false;
        return true;
    }

    private async Task<bool> StillOwnsLeaseAsync(CancellationToken ct)
    {
        if (lease is null)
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
            logger.LogWarning(ex, "The lease probe threw; treating that as a lost lease.");
            return false;
        }
    }

    private async Task StepDownAsync()
    {
        following = true;
        await DisposeConnectionAsync().ConfigureAwait(false);
        await ReleaseLeaseAsync().ConfigureAwait(false);
    }

    private async Task DisposeConnectionAsync()
    {
        var current = Interlocked.Exchange(ref connection, null);
        if (current is null)
        {
            return;
        }

        try
        {
            await current.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Closing the upsd connection threw.");
        }
    }

    private async Task ReleaseLeaseAsync()
    {
        isLeader = false;
        var current = Interlocked.Exchange(ref lease, null);
        if (current is null)
        {
            return;
        }

        try
        {
            await current.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Releasing the UPS connection lease threw.");
        }
    }

    private async Task TeardownAsync()
    {
        var context = AssemblyLoadContext.GetLoadContext(typeof(NutPlugin).Assembly);
        var handler = Interlocked.Exchange(ref unloadHandler, null);
        if (context is not null && handler is not null)
        {
            context.Unloading -= handler;
        }

        await DisposeConnectionAsync().ConfigureAwait(false);
        await ReleaseLeaseAsync().ConfigureAwait(false);
    }

    private static Guid DeviceIdFor(string sourceId) => new(MD5.HashData(Encoding.UTF8.GetBytes(sourceId)));

    private TimeSpan NextBackoff(ref int attempt)
    {
        attempt++;
        var exponent = Math.Min(attempt - 1, 16);
        return Backoff(TimeSpan.FromTicks(ReconnectBackoffMin.Ticks << exponent));
    }

    internal TimeSpan Backoff(TimeSpan baseDelay)
    {
        var ceiling = ReconnectBackoffMax / (1 + BackoffJitter);
        return Jitter(baseDelay < ceiling ? baseDelay : ceiling, BackoffJitter);
    }

    private static void CancelQuietly(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static string DescribeNames(IReadOnlyList<string> names)
    {
        const int shown = 10;
        const int maxLength = 64;
        if (names.Count == 0)
        {
            return "none";
        }

        var listed = string.Join(", ", names.Take(shown).Select(n => n.Length > maxLength ? n[..maxLength] + "…" : n));
        return names.Count > shown ? $"{listed} and {names.Count - shown} more" : listed;
    }

    private static TimeSpan Jitter(TimeSpan interval, double fraction) =>
        interval + TimeSpan.FromMilliseconds(
            RandomNumberGenerator.GetInt32(0, (int)(interval.TotalMilliseconds * fraction) + 1));

    [LoggerMessage(Level = LogLevel.Information, Message = "NUT plugin instance {InstanceId} is not configured yet: {Problem}")]
    private static partial void LogNotConfigured(ILogger logger, Guid instanceId, string? problem);

    [LoggerMessage(Level = LogLevel.Information, Message = "NUT plugin {InstanceId} starting for {SourceId}.")]
    private static partial void LogStarting(ILogger logger, Guid instanceId, string sourceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Publishing the UPS reading failed again: {Reason}")]
    private static partial void LogPublishFailedAgain(ILogger logger, string reason);
}
