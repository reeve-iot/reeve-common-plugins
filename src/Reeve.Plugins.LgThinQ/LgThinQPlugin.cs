using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.LgThinQ.Api;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.LgThinQ;

public sealed partial class LgThinQPlugin : IInputPlugin
{
    private const string LeaseResource = "lg-thinq-account";
    private const int FailuresBeforeOffline = 2;

    private const string MissingHttp =
        "The http.outbound permission is not granted, so LG cannot be reached. Grant it on the plugin's permissions page.";

    private const string MissingSettings =
        "The settings permission is not granted, so the client id LG knows this instance by cannot be kept. Grant it on the plugin's permissions page.";

    private const string MissingTrust = "This Reeve host offers no TLS trust to plugins, so the push connection cannot be checked.";

    private readonly Guid instanceId;
    private readonly IPluginHostServices host;
    private readonly ILogger logger;
    private readonly IPluginConnectionOwnership? ownership;
    private readonly LgThinQConfig? config;
    private readonly string? problem;

    private CancellationTokenSource? lifetime;
    private CancellationToken lifetimeToken;
    private Task? worker;
    private HttpClient? http;
    private IPluginConnectionLease? lease;
    private Action<AssemblyLoadContext>? unloadHandler;
    private TaskCompletionSource wake = NewSignal();

    private volatile ThinQAccount? account;
    private volatile Failure? failure;
    private volatile string? pushProblem;
    private volatile bool started;
    private volatile bool following;
    private volatile bool ready;
    private volatile bool resyncRequested;

    public LgThinQPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
    {
        this.instanceId = instanceId;
        host = hostServices ?? throw new ArgumentNullException(nameof(hostServices));
        logger = host.Logger;
        ownership = host.TryGet<IPluginConnectionOwnership>();
        try
        {
            this.config = LgThinQConfig.Parse(config, logger);
        }
        catch (ArgumentException ex)
        {
            problem = ex.Message;
            return;
        }

        problem = host.TryGet<IHttpEgress>() is null ? MissingHttp
            : host.TryGet<ISettingsStoreAccess>() is null ? MissingSettings
            : host.TryGet<IHostTlsTrust>() is null ? MissingTrust
            : null;
    }

    public bool SupportsTypedCommands => true;

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    internal TimeSpan CommandSpacing { get; init; } = TimeSpan.FromSeconds(2);

    internal TimeSpan FollowerRetryInterval { get; init; } = TimeSpan.FromSeconds(45);

    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(15);

    internal TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(10);

    internal Action? StepCompleted { get; init; }

    internal TimeSpan Tick { get; init; } = TimeSpan.FromMinutes(1);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (problem is not null)
        {
            LogNotStarting(logger, instanceId, problem);
            return Task.CompletedTask;
        }

        if (worker is not null)
        {
            return Task.CompletedTask;
        }

        LogStarting(logger, instanceId, config!);
        http = host.TryGet<IHttpEgress>()!.CreateHttpClient(new PluginHttpClientOptions { Timeout = RequestTimeout });
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        failure = null;
        started = true;

        if (AssemblyLoadContext.GetLoadContext(typeof(LgThinQPlugin).Assembly) is { } context)
        {
            unloadHandler = _ => lifetime?.Cancel();
            context.Unloading += unloadHandler;
        }

        lifetimeToken = lifetime.Token;
        worker = Task.Run(() => RunAsync(lifetimeToken), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        started = false;
        if (lifetime is not null)
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
        }

        if (worker is not null)
        {
            try
            {
                await worker.WaitAsync(StopTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                logger.LogWarning("The LG ThinQ worker did not finish within the timeout; releasing resources anyway.");
            }

            worker = null;
        }

        if (unloadHandler is not null && AssemblyLoadContext.GetLoadContext(typeof(LgThinQPlugin).Assembly) is { } context)
        {
            context.Unloading -= unloadHandler;
            unloadHandler = null;
        }

        Interlocked.Exchange(ref http, null)?.Dispose();
        Interlocked.Exchange(ref lifetime, null)?.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None).ConfigureAwait(false);

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (!started)
        {
            return;
        }

        if (ownership is not null && following)
        {
            await HolderCommand.SendAsync(
                ct => ownership.TriggerResyncOnHolderAsync(LeaseResource, ct),
                "the LG ThinQ account", "the resync", cancellationToken).ConfigureAwait(false);
            return;
        }

        resyncRequested = true;
        Wake();
    }

    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The LG ThinQ plugin accepts typed canonical commands only.");

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (problem is not null)
        {
            throw new InvalidOperationException($"The plugin is not running: {problem}");
        }

        if (!started)
        {
            throw new InvalidOperationException("The plugin is stopped, so the command was not sent.");
        }

        if (ownership is not null && following)
        {
            await HolderCommand.SendAsync(
                ct => ownership.SendDeviceCommandToHolderAsync(LeaseResource, deviceSourceId, command, ct),
                "the LG ThinQ account", "the command", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (account is not { } holder)
        {
            throw new InvalidOperationException("The appliances have not been read from LG yet, so the command was not sent.");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeToken);
        try
        {
            await holder.ExecuteAsync(deviceSourceId, command, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The plugin stopped during the command. Check the appliance before you repeat it.", ex);
        }
    }

    public PluginHealthReport GetHealth()
    {
        var now = Clock.GetUtcNow();
        return this switch
        {
            { problem: { } missing } => new(PluginHealthStatus.NotConfigured, missing, now),
            { started: false } => new(PluginHealthStatus.Unknown, "Not started.", now),
            { following: true } => new(PluginHealthStatus.Healthy, "follower — another replica holds the LG connection", now),
            { failure: { } failed } => new(failed.NeedsOwner ? PluginHealthStatus.Unhealthy : PluginHealthStatus.Degraded, failed.Message, now),
            { ready: false } => new(PluginHealthStatus.Unknown, "Waiting for the first answer from LG.", now),
            { pushProblem: { } push } => new(PluginHealthStatus.Degraded,
                $"LG's push connection is down, so changes appear only every {config!.RefreshInterval.TotalMinutes:0} min: {push}", now),
            _ => new(PluginHealthStatus.Healthy, account?.Note, now),
        };
    }

    internal void Wake() => Volatile.Read(ref wake).TrySetResult();

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (await AcquireAsync(ct).ConfigureAwait(false))
                {
                    await HoldAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    await WaitAsync(Jitter(FollowerRetryInterval), ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                LogStopped(logger, instanceId);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "The LG ThinQ connection ended unexpectedly; starting it again.");
                failure = new Failure(ex.Message, NeedsOwner: ex is ThinQIdentityException);
                await WaitAsync(ThinQSchedule.FirstRetry, ct).ConfigureAwait(false);
            }
            finally
            {
                account = null;
                ready = false;
                await ReleaseAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task HoldAsync(CancellationToken ct)
    {
        var identity = new ThinQClientIdentity(instanceId, host.TryGet<ISettingsStoreAccess>()!, host.DataProtector, Clock);
        var clientId = await identity.GetOrCreateAsync(ct).ConfigureAwait(false);
        var api = new ThinQApi(http!, config!, clientId);
        var held = new ThinQAccount(api, host.DeviceEvents, Wake, Clock, logger) { CommandSpacing = CommandSpacing };
        await using var channel = new ThinQPushChannel(
            api, clientId, host.TryGet<IHostTlsTrust>()!.ValidationCallback, message => TakeMessageAsync(held, message, ct), Wake, Clock)
        {
            Timeout = RequestTimeout,
        };
        var schedule = new ThinQSchedule(config!.RefreshInterval);
        account = held;

        while (await StillOwnsAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var signal = Interlocked.Exchange(ref wake, NewSignal());
            signal.TrySetResult();
            await StepAsync(held, channel, schedule, ct).ConfigureAwait(false);
            StepCompleted?.Invoke();
            await WaitAsync(Tick, ct).ConfigureAwait(false);
        }

        logger.LogWarning("Lost the connection lease; closing the LG connection so a peer can take over.");
    }

    private async Task StepAsync(ThinQAccount held, ThinQPushChannel channel, ThinQSchedule schedule, CancellationToken ct)
    {
        var reconnects = channel.HasCredentials;
        if (reconnects)
        {
            await KeepPushAsync(held, channel, ct).ConfigureAwait(false);
        }

        if (schedule.IsPaused(Clock.GetUtcNow()))
        {
            return;
        }

        try
        {
            await SynchroniseAsync(held, schedule, ct).ConfigureAwait(false);
            if (!reconnects)
            {
                await KeepPushAsync(held, channel, ct).ConfigureAwait(false);
            }

            await held.ReadStatesAsync(ct).ConfigureAwait(false);
            ready = true;
            failure = null;
            if (schedule.TakeRenewal(Clock.GetUtcNow()))
            {
                await held.RenewSubscriptionsAsync(ct).ConfigureAwait(false);
            }

            await held.ReadEnergyAsync(ct).ConfigureAwait(false);
            schedule.Succeeded();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is ThinQApiException or HttpRequestException or OperationCanceledException or InvalidDataException)
        {
            await RecordAsync(ex, held, channel, schedule, ct).ConfigureAwait(false);
        }
    }

    private async Task TakeMessageAsync(ThinQAccount held, JsonObject message, CancellationToken ct)
    {
        try
        {
            await held.TakeMessageAsync(message, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "A pushed LG ThinQ message could not be published; the next update publishes the state.");
        }
    }

    private async Task KeepPushAsync(ThinQAccount held, ThinQPushChannel channel, CancellationToken ct)
    {
        if (await channel.EnsureAsync(ct).ConfigureAwait(false))
        {
            held.RequestStates();
        }

        pushProblem = channel.Problem;
    }

    private async Task SynchroniseAsync(ThinQAccount held, ThinQSchedule schedule, CancellationToken ct)
    {
        var resync = resyncRequested;
        if (!resync && !schedule.IsRefreshDue(Clock.GetUtcNow()))
        {
            return;
        }

        resyncRequested = false;
        try
        {
            await held.SynchroniseAsync(resync, ct).ConfigureAwait(false);
        }
        catch when (resync)
        {
            resyncRequested = true;
            throw;
        }

        schedule.Refreshed(Clock.GetUtcNow());
    }

    private async Task RecordAsync(Exception ex, ThinQAccount held, ThinQPushChannel channel, ThinQSchedule schedule, CancellationToken ct)
    {
        var kind = (ex as ThinQApiException)?.Kind;
        var delay = schedule.Failed(Clock.GetUtcNow(), kind is ThinQErrorKind.AccountRefused or ThinQErrorKind.CallLimit);
        var reason = ex is OperationCanceledException ? "LG did not answer in time." : ex is HttpRequestException ? "LG could not be reached." : ex.Message;
        failure = new Failure($"{reason} Asking again in {delay.TotalMinutes:0} min.", NeedsOwner: kind == ThinQErrorKind.AccountRefused);
        LogCallFailed(logger, reason, delay);
        if (schedule.Failures >= FailuresBeforeOffline && !channel.IsConnected)
        {
            await held.MarkUnavailableAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> AcquireAsync(CancellationToken ct)
    {
        if (ownership is null)
        {
            return true;
        }

        lease = await ownership.TryAcquireAsync(LeaseResource, ct).ConfigureAwait(false);
        following = lease is null;
        return !following;
    }

    private async Task<bool> StillOwnsAsync(CancellationToken ct)
    {
        if (ownership is null)
        {
            return true;
        }

        try
        {
            return lease is not null && await lease.IsStillOwnedAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The lease probe threw; treating that as a lost lease.");
            return false;
        }
    }

    private async Task ReleaseAsync()
    {
        if (Interlocked.Exchange(ref lease, null) is not { } current)
        {
            return;
        }

        following = true;
        try
        {
            await current.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Releasing the connection lease failed; it expires on its own.");
        }
    }

    private async Task WaitAsync(TimeSpan delay, CancellationToken ct) =>
        await Volatile.Read(ref wake).Task.WaitAsync(delay, Clock, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    private static TimeSpan Jitter(TimeSpan interval) =>
        interval + TimeSpan.FromMilliseconds(RandomNumberGenerator.GetInt32(0, (int)interval.TotalMilliseconds + 1));

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed record Failure(string Message, bool NeedsOwner);

    [LoggerMessage(Level = LogLevel.Information, Message = "LG ThinQ plugin instance {InstanceId} is not starting: {Problem}")]
    private static partial void LogNotStarting(ILogger logger, Guid instanceId, string problem);

    [LoggerMessage(Level = LogLevel.Information, Message = "LG ThinQ plugin {InstanceId} starting for {Config}.")]
    private static partial void LogStarting(ILogger logger, Guid instanceId, LgThinQConfig config);

    [LoggerMessage(Level = LogLevel.Debug, Message = "LG ThinQ plugin {InstanceId} stopped.")]
    private static partial void LogStopped(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "LG ThinQ: {Reason} Asking again in {Delay}.")]
    private static partial void LogCallFailed(ILogger logger, string reason, TimeSpan delay);
}
