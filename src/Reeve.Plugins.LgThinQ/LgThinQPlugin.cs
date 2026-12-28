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

public sealed partial class LgThinQPlugin : IInputPlugin, IInstanceRemovalHandler
{
    private const string LeaseResource = "lg-thinq-account";
    private const int FailuresBeforeOffline = 2;

    private static readonly TimeSpan LeaseProbeInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ShortestIdleWait = TimeSpan.FromSeconds(1);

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
    private DateTimeOffset leaseProbedAt;

    private volatile ThinQAccount? account;
    private volatile Failure? failure;
    private volatile string? pushProblem;
    private volatile string? pushNote;
    private volatile ThinQSchedule? schedule;
    private volatile bool started;
    private volatile bool following;
    private volatile bool ready;
    private volatile bool resyncRequested;
    private volatile bool deregistered;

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

    internal TimeSpan ConfirmationDelay { get; init; } = TimeSpan.FromSeconds(10);

    internal TimeSpan FollowerRetryInterval { get; init; } = TimeSpan.FromSeconds(45);

    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(15);

    internal TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(10);

    internal Func<Uri, bool> IsPushServer { get; init; } = ThinQRegions.IsPushServer;

    internal Action? StepCompleted { get; init; }

    internal Action? Waiting { get; init; }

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
        http = CreateHttpClient();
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

    public string? DescribeInstanceRemoval() =>
        problem is null ? "Reeve is also deregistered at LG, so that no unused client of it stays with the LG account." : null;

    public async Task OnInstanceRemovingAsync(CancellationToken cancellationToken)
    {
        await StopAsync(cancellationToken).ConfigureAwait(false);
        if (deregistered || host.TryGet<ISettingsStoreAccess>() is not { } settings)
        {
            return;
        }

        try
        {
            if (await Identity(settings).FindAsync(cancellationToken).ConfigureAwait(false) is not { } clientId)
            {
                return;
            }

            if (problem is not null)
            {
                throw new InvalidOperationException(problem);
            }

            using var farewell = CreateHttpClient();
            await new ThinQApi(farewell, config!, clientId).DeregisterAsync(cancellationToken).ConfigureAwait(false);
            deregistered = true;
        }
        catch (Exception ex)
        {
            LogClientLeft(logger, ex);
            throw;
        }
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

        if (schedule is { } plan && plan.IsAccountBlocked(Clock.GetUtcNow()))
        {
            throw new InvalidOperationException($"{failure?.Message ?? "LG refuses the calls of this account."} The command was not sent.");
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
        catch (Exception ex) when (ex.InnerException is ThinQApiException { ConcernsWholeAccount: true } refused && schedule is { } current)
        {
            Record(refused, current);
            throw;
        }
        finally
        {
            Wake();
        }
    }

    public PluginHealthReport GetHealth()
    {
        var now = Clock.GetUtcNow();
        return this switch
        {
            { problem: { } missing } => new(PluginHealthStatus.NotConfigured, missing, now),
            { started: false } => new(PluginHealthStatus.Unknown, "Not started.", now),
            { failure: { } failed } => new(failed.NeedsOwner ? PluginHealthStatus.Unhealthy : PluginHealthStatus.Degraded, failed.Message, now),
            { following: true } => new(PluginHealthStatus.Healthy, "follower — another replica holds the LG connection", now),
            { ready: false } => new(PluginHealthStatus.Unknown, "Waiting for the first answer from LG.", now),
            _ when Join(pushProblem, account?.Problem) is { Length: > 0 } problems => new(PluginHealthStatus.Degraded, problems, now),
            _ => new(PluginHealthStatus.Healthy, Join(account?.Note, pushNote), now),
        };
    }

    internal void Wake() => Volatile.Read(ref wake).TrySetResult();

    private async Task RunAsync(CancellationToken ct)
    {
        var restarts = new ThinQBackoff(ThinQSchedule.FirstRetry, ThinQSchedule.LongestRetry);
        while (!ct.IsCancellationRequested)
        {
            var since = Clock.GetUtcNow();
            TimeSpan? pause = null;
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
                if (Clock.GetUtcNow() - since >= ThinQBackoff.Lasting)
                {
                    restarts.Reset();
                }

                pause = restarts.Next();
                failure = new Failure(ex.Message, NeedsOwner: ex is ThinQIdentityException);
                logger.LogError(ex, "The LG ThinQ connection ended unexpectedly; starting it again in {Delay}.", pause);
            }
            finally
            {
                account = null;
                schedule = null;
                ready = false;
                await ReleaseAsync().ConfigureAwait(false);
            }

            if (pause is { } delay)
            {
                await PauseAsync(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HoldAsync(CancellationToken ct)
    {
        var clientId = await Identity(host.TryGet<ISettingsStoreAccess>()!).GetOrCreateAsync(ct).ConfigureAwait(false);
        var api = new ThinQApi(http!, config!, clientId) { IsPushServer = IsPushServer };
        var held = new ThinQAccount(api, host.DeviceEvents, Wake, Clock, logger)
        {
            CommandSpacing = CommandSpacing,
            ConfirmationDelay = ConfirmationDelay,
            BetweenAppliances = KeepLeaseAsync,
        };
        await using var channel = new ThinQPushChannel(
            api, clientId, host.TryGet<IHostTlsTrust>()!.ValidationCallback, message => TakeMessageAsync(held, message, ct), Wake, Clock, logger)
        {
            Timeout = RequestTimeout,
        };
        var plan = new ThinQSchedule(config!.RefreshInterval);
        schedule = plan;
        account = held;

        while (await StillOwnsAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var readings = held.Readings;
            try
            {
                await StepAsync(held, channel, plan, ct).ConfigureAwait(false);
            }
            catch (LeaseLostException)
            {
                break;
            }

            StepCompleted?.Invoke();
            var now = Clock.GetUtcNow();
            await WaitAsync(plan.IsPaused(now) ? Tick : NextWait(held.TimeToNextRead(now, Tick), held.Readings > readings), ct).ConfigureAwait(false);
        }

        logger.LogWarning("Lost the connection lease; closing the LG connection so a peer can take over.");
    }

    private async Task StepAsync(ThinQAccount held, ThinQPushChannel channel, ThinQSchedule plan, CancellationToken ct)
    {
        var reconnects = channel.HasCredentials;
        if (reconnects)
        {
            await KeepPushAsync(channel, plan, ct).ConfigureAwait(false);
        }

        if (plan.IsPaused(Clock.GetUtcNow()))
        {
            return;
        }

        try
        {
            await SynchroniseAsync(held, plan, ct).ConfigureAwait(false);
            await held.RetryAsync(ct).ConfigureAwait(false);
            if (!reconnects)
            {
                await KeepPushAsync(channel, plan, ct).ConfigureAwait(false);
            }

            if (plan.TakeReread(Clock.GetUtcNow()))
            {
                held.RequestStates();
            }

            await held.ReadStatesAsync(ct).ConfigureAwait(false);
            held.ReviewTroubles();
            ready = true;
            await held.RenewSubscriptionsAsync(ct).ConfigureAwait(false);
            held.ReviewTroubles();
            await held.ReadEnergyAsync(ct).ConfigureAwait(false);
            if (plan.TrySucceed(Clock.GetUtcNow()))
            {
                failure = null;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is ThinQApiException or HttpRequestException or OperationCanceledException or InvalidDataException)
        {
            Record(ex, plan);
            if (plan.Failures >= FailuresBeforeOffline && !channel.IsConnected)
            {
                await held.MarkUnavailableAsync(ct).ConfigureAwait(false);
            }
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

    private async Task KeepPushAsync(ThinQPushChannel channel, ThinQSchedule plan, CancellationToken ct)
    {
        try
        {
            if (await channel.EnsureAsync(ct).ConfigureAwait(false))
            {
                plan.RequestReread();
            }
        }
        finally
        {
            pushProblem = channel.Problem;
            pushNote = channel.Note;
        }
    }

    private async Task SynchroniseAsync(ThinQAccount held, ThinQSchedule plan, CancellationToken ct)
    {
        var resync = resyncRequested;
        if (!resync && !plan.IsRefreshDue(Clock.GetUtcNow()))
        {
            return;
        }

        resyncRequested = false;
        try
        {
            await held.SynchroniseAsync(resync, ct).ConfigureAwait(false);
            plan.Refreshed(Clock.GetUtcNow());
        }
        catch when (resync)
        {
            resyncRequested = true;
            throw;
        }
    }

    private void Record(Exception ex, ThinQSchedule plan)
    {
        var kind = (ex as ThinQApiException)?.Kind;
        var delay = plan.Failed(Clock.GetUtcNow(), ex is ThinQApiException { ConcernsWholeAccount: true });
        var reason = ex switch
        {
            OperationCanceledException => "LG did not answer in time.",
            HttpRequestException => "LG could not be reached.",
            _ => ex.Message,
        };
        failure = new Failure($"{reason} Asking again in {delay.TotalMinutes:0} min.", NeedsOwner: kind == ThinQErrorKind.AccountRefused);
        LogCallFailed(logger, reason, delay);
    }

    private HttpClient CreateHttpClient() =>
        host.TryGet<IHttpEgress>()!.CreateHttpClient(new PluginHttpClientOptions { Timeout = RequestTimeout });

    private ThinQClientIdentity Identity(ISettingsStoreAccess settings) => new(instanceId, settings, host.DataProtector, Clock);

    private async Task<bool> AcquireAsync(CancellationToken ct)
    {
        if (ownership is null)
        {
            return true;
        }

        lease = await ownership.TryAcquireAsync(LeaseResource, ct).ConfigureAwait(false);
        following = lease is null;
        if (following)
        {
            failure = null;
        }

        return !following;
    }

    private async Task KeepLeaseAsync(CancellationToken ct)
    {
        if (Clock.GetUtcNow() - leaseProbedAt >= LeaseProbeInterval && !await StillOwnsAsync(ct).ConfigureAwait(false))
        {
            throw new LeaseLostException();
        }
    }

    private async Task<bool> StillOwnsAsync(CancellationToken ct)
    {
        leaseProbedAt = Clock.GetUtcNow();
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

    private async Task PauseAsync(TimeSpan delay, CancellationToken ct)
    {
        var until = Clock.GetUtcNow() + delay;
        while (!ct.IsCancellationRequested)
        {
            var left = until - Clock.GetUtcNow();
            if (left <= TimeSpan.Zero)
            {
                return;
            }

            Waiting?.Invoke();
            await WaitAsync(left < Tick ? left : Tick, ct).ConfigureAwait(false);
        }
    }

    private async Task WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        var signal = Volatile.Read(ref wake);
        await signal.Task.WaitAsync(delay, Clock, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (signal.Task.IsCompleted)
        {
            Volatile.Write(ref wake, NewSignal());
        }
    }

    internal static TimeSpan NextWait(TimeSpan due, bool hasRead) =>
        hasRead || due > ShortestIdleWait ? due : ShortestIdleWait;

    private static string Join(params string?[] parts) => string.Join(' ', parts.Where(part => !string.IsNullOrEmpty(part)));

    private static TimeSpan Jitter(TimeSpan interval) =>
        interval + TimeSpan.FromMilliseconds(RandomNumberGenerator.GetInt32(0, (int)interval.TotalMilliseconds + 1));

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class LeaseLostException : Exception;

    private sealed record Failure(string Message, bool NeedsOwner);

    [LoggerMessage(Level = LogLevel.Information, Message = "LG ThinQ plugin instance {InstanceId} is not starting: {Problem}")]
    private static partial void LogNotStarting(ILogger logger, Guid instanceId, string problem);

    [LoggerMessage(Level = LogLevel.Information, Message = "LG ThinQ plugin {InstanceId} starting for {Config}.")]
    private static partial void LogStarting(ILogger logger, Guid instanceId, LgThinQConfig config);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The client of this deleted instance could not be deregistered at LG and may stay registered there.")]
    private static partial void LogClientLeft(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "LG ThinQ plugin {InstanceId} stopped.")]
    private static partial void LogStopped(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "LG ThinQ: {Reason} Asking again in {Delay}.")]
    private static partial void LogCallFailed(ILogger logger, string reason, TimeSpan delay);
}
