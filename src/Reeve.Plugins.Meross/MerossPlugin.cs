using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Meross.Devices;
using Reeve.Plugins.Meross.Protocol;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.Meross;

public sealed partial class MerossPlugin : IInputPlugin
{
    private const string MissingPermission =
        "The http.outbound permission is not granted, so the device cannot be reached. Grant it on the plugin's permissions page.";

    private readonly Guid instanceId;
    private readonly IPluginHostServices hostServices;
    private readonly ILogger logger;
    private readonly IPluginConnectionOwnership? ownership;
    private readonly IHttpEgress? egress;

    private readonly MerossConfig? config;
    private readonly string? configError;

    private readonly SemaphoreSlim deviceLock = new(1, 1);
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly Dictionary<string, (JsonObject Reply, DateTimeOffset At)> slowReplies = new(StringComparer.Ordinal);
    private readonly HashSet<string> announcedSourceIds = new(StringComparer.Ordinal);

    private CancellationTokenSource? lifetimeCts;
    private Task? workerTask;
    private Action<AssemblyLoadContext>? unloadHandler;

    private HttpClient? http;
    private MerossClient? client;
    private IPluginConnectionLease? lease;
    private JsonObject? abilities;
    private MerossLayout? layout;
    private MerossSnapshot? lastSnapshot;
    private string? announcedSignature;

    private DateTimeOffset? lastSuccessfulPoll;
    private string? lastError;
    private int failedAttempts;
    private volatile bool started;
    private volatile bool isLeader;
    private volatile bool announceRequested;
    private bool reportedUnavailable;

    public MerossPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
    {
        this.instanceId = instanceId;
        this.hostServices = hostServices ?? throw new ArgumentNullException(nameof(hostServices));
        logger = hostServices.Logger;
        ownership = hostServices.TryGet<IPluginConnectionOwnership>();
        egress = hostServices.TryGet<IHttpEgress>();

        try
        {
            this.config = MerossConfig.Parse(config, logger);
        }
        catch (ArgumentException ex)
        {
            configError = ex.Message;
        }
    }

    public bool SupportsTypedCommands => true;

    internal bool IsLeader => isLeader;

    internal TimeSpan FollowerRetryInterval { get; set; } = TimeSpan.FromSeconds(45);

    internal TimeSpan? PollIntervalOverride { get; set; }

    internal TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(5);

    internal TimeSpan RefusedRetryDelay { get; set; } = TimeSpan.FromMinutes(5);

    internal TimeSpan SlowPollInterval { get; set; } = TimeSpan.FromSeconds(60);

    internal TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (config is null || egress is null)
        {
            LogNotStarting(logger, instanceId, configError ?? MissingPermission);
            return Task.CompletedTask;
        }

        LogStarting(logger, instanceId, config);

        http = egress.CreateHttpClient(new PluginHttpClientOptions { Timeout = RequestTimeout });
        client = new MerossClient(http, config.Host, config.Key);
        lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        announcedSignature = null;
        started = true;

        var context = AssemblyLoadContext.GetLoadContext(typeof(MerossPlugin).Assembly);
        if (context is not null)
        {
            unloadHandler = _ => lifetimeCts?.Cancel();
            context.Unloading += unloadHandler;
        }

        workerTask = Task.Run(() => RunAsync(lifetimeCts.Token), CancellationToken.None);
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
                await workerTask.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                logger.LogWarning("The Meross plugin worker did not finish within the timeout; releasing resources anyway.");
            }

            workerTask = null;
        }

        await TeardownAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        started = false;

        if (lifetimeCts is not null)
        {
            await lifetimeCts.CancelAsync().ConfigureAwait(false);
        }

        await TeardownAsync().ConfigureAwait(false);
        lifetimeCts?.Dispose();
        lifetimeCts = null;
    }

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (config is null || !started)
        {
            return;
        }

        if (ownership is not null && !isLeader)
        {
            await HolderCommand.SendAsync(
                ct => ownership.TriggerResyncOnHolderAsync(config.Host, ct),
                "the Meross device", "the resync", cancellationToken).ConfigureAwait(false);
            return;
        }

        announceRequested = true;
        Wake();
    }

    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The Meross plugin accepts typed canonical commands only.");

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (config is null || client is null)
        {
            throw new InvalidOperationException($"The plugin is not running: {configError ?? MissingPermission}");
        }

        if (ownership is not null && !isLeader)
        {
            await HolderCommand.SendAsync(
                ct => ownership.SendDeviceCommandToHolderAsync(config.Host, deviceSourceId, command, ct),
                "the Meross device", "the command", cancellationToken).ConfigureAwait(false);
            return;
        }

        await deviceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ExecuteCommandLockedAsync(deviceSourceId, command, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            deviceLock.Release();
        }
    }

    public PluginHealthReport GetHealth()
    {
        var now = DateTimeOffset.UtcNow;

        if (config is null || egress is null)
        {
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, configError ?? MissingPermission, now);
        }

        if (!started)
        {
            return new PluginHealthReport(PluginHealthStatus.Unknown, "Not started.", now);
        }

        if (!isLeader && lastError is null)
        {
            return new PluginHealthReport(PluginHealthStatus.Healthy, "follower — another replica polls the device", now);
        }

        if (lastSuccessfulPoll is null || lastError is not null)
        {
            return new PluginHealthReport(PluginHealthStatus.Degraded, lastError ?? "No answer from the device yet.", now);
        }

        var age = now - lastSuccessfulPoll.Value;
        return age > (PollIntervalOverride ?? config.PollInterval) * 3
            ? new PluginHealthReport(PluginHealthStatus.Degraded, $"Last answer from the device {age.TotalSeconds:0} s ago.", now)
            : new PluginHealthReport(PluginHealthStatus.Healthy, null, now);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!await TryPromoteToLeaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    await DelayAsync(Jitter(FollowerRetryInterval), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await LeaderLoopAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is MerossKeyException or MerossUnsupportedDeviceException)
            {
                logger.LogError("The Meross device at {Host} cannot be used: {Reason}", config!.Host, ex.Message);
                await FailAsync(ex.Message, RefusedRetryDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failedAttempts++;
                var delay = RetryBaseDelay * Math.Pow(2, Math.Min(failedAttempts - 1, 6));
                logger.LogWarning(ex,
                    "Polling the Meross device at {Host} failed (attempt {Attempt}); retrying in {Delay}.", config!.Host, failedAttempts, delay);
                await FailAsync(ex.Message, delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task FailAsync(string reason, TimeSpan delay, CancellationToken cancellationToken)
    {
        lastError = reason;
        try
        {
            await ReportUnavailableAsync(cancellationToken).ConfigureAwait(false);
            await ReleaseLeaseExclusiveAsync().ConfigureAwait(false);
            await DelayAsync(delay, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task LeaderLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (!await StillOwnsLeaseAsync(cancellationToken).ConfigureAwait(false))
            {
                logger.LogWarning("Lost the connection lease; stopping the polling so a peer can take over.");
                await ReleaseLeaseExclusiveAsync().ConfigureAwait(false);
                return;
            }

            await deviceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await PollAndPublishAsync(cancellationToken).ConfigureAwait(false);
                failedAttempts = 0;
            }
            finally
            {
                deviceLock.Release();
            }

            await WaitForNextPollAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task PollAndPublishAsync(CancellationToken cancellationToken)
    {
        abilities ??= await ReadAbilitiesAsync(cancellationToken).ConfigureAwait(false);

        var all = await client!.GetAsync(MerossNamespaces.SystemAll, new JsonObject { ["all"] = new JsonObject() }, cancellationToken).ConfigureAwait(false);
        var identity = MerossIdentity.Read(all, abilities);
        var current = MerossLayoutBuilder.Build(identity, all, config!.FriendlyName ?? $"Meross {identity.Type}");

        if (current.Units.Count == 0)
        {
            throw new MerossUnsupportedDeviceException(
                $"The device type {identity.Type} offers no function this plugin supports.");
        }

        var snapshot = new MerossSnapshot(all, await RunPollsAsync(current.Polls, cancellationToken).ConfigureAwait(false));
        var now = DateTimeOffset.UtcNow;

        layout = current;
        lastSnapshot = snapshot;

        await AnnounceAsync(current, identity, cancellationToken).ConfigureAwait(false);

        foreach (var unit in current.Units)
        {
            if (unit.Read(snapshot, now) is { } state)
            {
                await hostServices.DeviceEvents
                    .DeviceStateChangedAsync(unit.SourceId, state, rawVendorPayload: null, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        reportedUnavailable = false;
        lastSuccessfulPoll = now;
        lastError = null;
    }

    private async Task<JsonObject> ReadAbilitiesAsync(CancellationToken cancellationToken)
    {
        var reply = await client!.GetAsync(MerossNamespaces.SystemAbility, new JsonObject { ["ability"] = new JsonObject() }, cancellationToken).ConfigureAwait(false);
        var read = reply.Child("ability")
            ?? throw new MerossProtocolException("The device's ability list is missing from its answer.");

        if (read.ContainsKey(MerossNamespaces.EncryptEcdhe))
        {
            throw new MerossUnsupportedDeviceException(
                "The device accepts only encrypted local messages, which this plugin does not support.");
        }

        return read;
    }

    private async Task<Dictionary<string, IReadOnlyList<JsonObject>>> RunPollsAsync(
        IReadOnlyList<MerossPoll> polls, CancellationToken cancellationToken)
    {
        var replies = new Dictionary<string, IReadOnlyList<JsonObject>>(StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;

        foreach (var poll in polls)
        {
            var reply = await RunPollAsync(poll, now, cancellationToken).ConfigureAwait(false);
            if (reply is null)
            {
                continue;
            }

            if (!replies.TryGetValue(poll.Namespace, out var list))
            {
                replies[poll.Namespace] = list = new List<JsonObject>();
            }

            ((List<JsonObject>)list).Add(reply);
        }

        return replies;
    }

    private async Task<JsonObject?> RunPollAsync(MerossPoll poll, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (poll.Slow && slowReplies.TryGetValue(poll.Id, out var cached) && now - cached.At < SlowPollInterval)
        {
            return cached.Reply;
        }

        try
        {
            var reply = await client!.GetAsync(poll.Namespace, poll.Payload, cancellationToken).ConfigureAwait(false);
            if (poll.Slow)
            {
                slowReplies[poll.Id] = (reply, now);
            }

            return reply;
        }
        catch (MerossDeviceErrorException ex)
        {
            LogPollRefused(logger, poll.Namespace, ex.Code);
            return null;
        }
    }

    private async Task AnnounceAsync(MerossLayout current, MerossIdentity identity, CancellationToken cancellationToken)
    {
        var signature = current.Signature;
        if (signature == announcedSignature && !announceRequested)
        {
            return;
        }

        announceRequested = false;

        foreach (var removed in announcedSourceIds.Except(current.Units.Select(unit => unit.SourceId)).ToList())
        {
            await hostServices.DeviceEvents.DeviceRemovedAsync(removed, cancellationToken).ConfigureAwait(false);
            announcedSourceIds.Remove(removed);
        }

        foreach (var unit in current.Units)
        {
            await hostServices.DeviceEvents.DeviceDiscoveredAsync(unit.Describe(), cancellationToken).ConfigureAwait(false);
            announcedSourceIds.Add(unit.SourceId);
        }

        LogAnnounced(logger, identity.Type, identity.FirmwareVersion, config!.Host, current.Units.Count);
        announcedSignature = signature;
    }

    private async Task ExecuteCommandLockedAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        if (layout is null || lastSnapshot is null)
        {
            throw new InvalidOperationException(
                "The Meross device has not answered yet (starting up or retrying after a failure); the command was not sent.");
        }

        var unit = layout.Units.FirstOrDefault(candidate => candidate.SourceId == deviceSourceId)
            ?? throw new InvalidOperationException($"The Meross device has no part with the id {deviceSourceId}.");

        var requests = unit.Translate(command, lastSnapshot);
        if (requests.Count == 0)
        {
            throw new NotSupportedException($"The command for {unit.FriendlyName} carries no value.");
        }

        foreach (var request in requests)
        {
            await client!.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await PollAndPublishAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Reading the state back after a command failed; the next poll publishes it.");
        }
    }

    private async Task<bool> TryPromoteToLeaderAsync(CancellationToken cancellationToken)
    {
        if (isLeader)
        {
            return true;
        }

        if (ownership is not null)
        {
            lease = await ownership.TryAcquireAsync(config!.Host, cancellationToken).ConfigureAwait(false);
            if (lease is null)
            {
                lastError = null;
                return false;
            }
        }

        isLeader = true;
        return true;
    }

    private async Task<bool> StillOwnsLeaseAsync(CancellationToken cancellationToken)
    {
        if (lease is null)
        {
            return true;
        }

        try
        {
            return await lease.IsStillOwnedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The lease probe threw; treating that as a lost lease.");
            return false;
        }
    }

    private async Task ReportUnavailableAsync(CancellationToken cancellationToken)
    {
        if (!isLeader || reportedUnavailable)
        {
            return;
        }

        try
        {
            foreach (var sourceId in announcedSourceIds)
            {
                await hostServices.DeviceEvents.DeviceAvailabilityChangedAsync(sourceId, false, cancellationToken).ConfigureAwait(false);
            }

            reportedUnavailable = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not report the Meross device unavailable.");
        }
    }

    private async Task ReleaseLeaseExclusiveAsync()
    {
        await deviceLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            abilities = null;
            var current = Interlocked.Exchange(ref lease, null);
            if (current is not null)
            {
                await current.DisposeAsync().ConfigureAwait(false);
            }

            isLeader = false;
        }
        finally
        {
            deviceLock.Release();
        }
    }

    private async Task TeardownAsync()
    {
        var context = AssemblyLoadContext.GetLoadContext(typeof(MerossPlugin).Assembly);
        if (context is not null && unloadHandler is not null)
        {
            context.Unloading -= unloadHandler;
            unloadHandler = null;
        }

        await ReleaseLeaseExclusiveAsync().ConfigureAwait(false);
        Interlocked.Exchange(ref http, null)?.Dispose();
    }

    private void Wake()
    {
        try
        {
            wake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private async Task WaitForNextPollAsync(CancellationToken cancellationToken) =>
        await wake.WaitAsync(PollIntervalOverride ?? config!.PollInterval, cancellationToken).ConfigureAwait(false);

    private static TimeSpan Jitter(TimeSpan interval) =>
        interval + TimeSpan.FromMilliseconds(RandomNumberGenerator.GetInt32(0, (int)interval.TotalMilliseconds + 1));

    private static Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        delay <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(delay, cancellationToken);

    [LoggerMessage(Level = LogLevel.Information, Message = "Meross plugin instance {InstanceId} is not starting: {Problem}")]
    private static partial void LogNotStarting(ILogger logger, Guid instanceId, string problem);

    [LoggerMessage(Level = LogLevel.Information, Message = "Meross plugin {InstanceId} starting for {Config}.")]
    private static partial void LogStarting(ILogger logger, Guid instanceId, MerossConfig config);

    [LoggerMessage(Level = LogLevel.Information, Message = "Meross {Type} (firmware {Firmware}) at {Host} announced as {Count} device(s).")]
    private static partial void LogAnnounced(ILogger logger, string type, string? firmware, string host, int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The device refused {Namespace} with error code {Code}; its values are reported as absent.")]
    private static partial void LogPollRefused(ILogger logger, string @namespace, int? code);
}
