using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAbstractions.Repairs;
using Reeve.Plugins.AndroidTvRemote.Pairing;
using Reeve.Plugins.AndroidTvRemote.Protocol;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.AndroidTvRemote;

internal sealed record AndroidTvRemotePauses
{
    public static readonly AndroidTvRemotePauses Default = new();

    public TimeSpan Probe { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan Lease { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan FirstReconnect { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan LongestReconnect { get; init; } = TimeSpan.FromMinutes(1);

    public TimeSpan NotWelcome { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan Steady { get; init; } = TimeSpan.FromSeconds(10);
}

internal sealed partial class AndroidTvRemotePlugin : IInputPlugin, IPluginDiagnostics
{
    internal const string PairingRefusedIssue = "PAIRING_REFUSED";

    private readonly Guid instanceId;
    private readonly IPluginHostServices host;
    private readonly ILogger logger;
    private readonly IPluginConnectionOwnership? ownership;
    private readonly ISettingsStoreAccess? settingsAccess;
    private readonly string? configurationError;
    private readonly SemaphoreSlim commandGate = new(1, 1);
    private readonly CancellationTokenSource stopping = new();
    private readonly CancellationToken stopped;

    private volatile AndroidTvRemoteSettings? settings;
    private Task? loop;
    private volatile RemoteLink? link;
    private volatile string? problem;
    private volatile string? refusal;
    private volatile bool following;
    private volatile TaskCompletionSource wake = NewSignal();
    private IPluginConnectionLease? lease;
    private bool pairingIsCurrent;
    private bool volumeSeen;
    private int resyncs;
    private int disposed;

    internal TvPorts Ports { get; init; } = TvPorts.Default;
    internal TvLinkTimes Times { get; init; } = TvLinkTimes.Default;
    internal AndroidTvRemoteCommandTimes CommandTimes { get; init; } = AndroidTvRemoteCommandTimes.Default;
    internal AndroidTvRemotePauses Pauses { get; init; } = AndroidTvRemotePauses.Default;
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    public AndroidTvRemotePlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        this.instanceId = instanceId;
        this.host = host;
        stopped = stopping.Token;
        logger = host.Logger;
        ownership = host.TryGet<IPluginConnectionOwnership>();
        settingsAccess = host.TryGet<ISettingsStoreAccess>();
        following = ownership is not null;
        _ = AndroidTvRemoteSettings.TryParse(config, out var parsed, out configurationError);
        settings = parsed;
    }

    public bool SupportsTypedCommands => true;

    private AndroidTvRemoteSettings Tv => settings!;

    private string Subject => $"the connection to the TV at {Tv.Host}";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (settings is null)
        {
            LogNotStarted(logger, instanceId, configurationError!);
            return Task.CompletedTask;
        }

        loop = Task.Run(() => RunAsync(stopped), CancellationToken.None);
        return Task.CompletedTask;
    }

    private enum Attempt { NoLease, NotWelcome, Failed, Steady }

    private async Task RunAsync(CancellationToken ct)
    {
        var delay = Pauses.FirstReconnect;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var outcome = await AttemptAsync(ct).ConfigureAwait(false);
                if (outcome is Attempt.Steady or Attempt.NoLease) delay = Pauses.FirstReconnect;
                var pause = outcome switch
                {
                    Attempt.NoLease => Pauses.Lease,
                    Attempt.NotWelcome => Pauses.NotWelcome,
                    _ => delay,
                };
                if (outcome is Attempt.Failed) delay = Min(delay * 2, Pauses.LongestReconnect);
                await WaitForNextAttemptAsync(Jittered(pause), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            await ReleaseLeaseAsync().ConfigureAwait(false);
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static TimeSpan Jittered(TimeSpan delay) => delay + (delay * (Random.Shared.NextDouble() / 2));

    private static TimeSpan WholeMilliseconds(TimeSpan delay) => TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds));

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Signal() => wake.TrySetResult();

    private async Task<bool> PauseAsync(TimeSpan delay, CancellationToken ct)
    {
        var signal = wake;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await Task.WhenAny(Task.Delay(WholeMilliseconds(delay), Clock, limit.Token), signal.Task).ConfigureAwait(false);
        await limit.CancelAsync().ConfigureAwait(false);
        if (!signal.Task.IsCompleted) return false;
        Interlocked.CompareExchange(ref wake, NewSignal(), signal);
        return true;
    }

    private async Task WaitForNextAttemptAsync(TimeSpan delay, CancellationToken ct)
    {
        var start = Clock.GetTimestamp();
        while (delay - Clock.GetElapsedTime(start) is { Ticks: > 0 } left)
        {
            bool woken;
            using (var held = Held(ct))
                woken = await PauseAsync(lease is null ? left : Min(left, Pauses.Probe), held.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (woken) return;
            if (await StillOwnedAsync(ct).ConfigureAwait(false)) continue;

            LogLeaseLost(logger, instanceId);
            await ReleaseLeaseAsync().ConfigureAwait(false);
            (start, delay) = (Clock.GetTimestamp(), Jittered(Pauses.Lease));
        }
    }

    private CancellationTokenSource Held(CancellationToken ct) =>
        CancellationTokenSource.CreateLinkedTokenSource(ct, lease?.Lost ?? CancellationToken.None);

    private async Task<bool> AcquireLeaseAsync(CancellationToken ct)
    {
        if (ownership is null || lease is not null) return true;
        try
        {
            lease = await ownership.TryAcquireAsync(Tv.DeviceId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogLeaseNotAcquired(logger, ex, instanceId);
        }

        if (lease is null) return false;
        problem = null;
        refusal = null;
        pairingIsCurrent = false;
        following = false;
        return true;
    }

    private async Task ReleaseLeaseAsync()
    {
        if (lease is not { } held) return;
        following = true;
        lease = null;
        try
        {
            await held.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogLeaseNotReleased(logger, ex, instanceId);
        }
    }

    private async Task<Attempt> AttemptAsync(CancellationToken ct)
    {
        if (!await AcquireLeaseAsync(ct).ConfigureAwait(false)) return Attempt.NoLease;
        using var held = Held(ct);
        try
        {
            await ReadSavedPairingAsync(held.Token).ConfigureAwait(false);
            return await ConnectAndServeAsync(held.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is LeaseLostException || (ex is OperationCanceledException && held.IsCancellationRequested))
        {
            ct.ThrowIfCancellationRequested();
            return await YieldAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogUnexpected(logger, ex, instanceId);
            if (!await StillOwnedAsync(ct).ConfigureAwait(false)) return await YieldAsync().ConfigureAwait(false);
            await ReportLostAsync($"Reporting the TV to Reeve failed ({ex.GetType().Name}). The log has the reason.", ct).ConfigureAwait(false);
            return Attempt.Failed;
        }
    }

    private async Task<Attempt> YieldAsync()
    {
        LogLeaseLost(logger, instanceId);
        await ReleaseLeaseAsync().ConfigureAwait(false);
        return Attempt.NoLease;
    }

    private async Task ReadSavedPairingAsync(CancellationToken ct)
    {
        if (pairingIsCurrent || settingsAccess is null) return;
        try
        {
            var saved = await settingsAccess.WithSettingsStoreAsync(
                (store, c) => store.GetInstanceConfigAsync(instanceId, c), ct).ConfigureAwait(false);
            pairingIsCurrent = true;
            if (!AndroidTvRemoteSettings.TryParse(saved, out var read, out _)) return;
            if (read!.DeviceId != Tv.DeviceId || read.Certificate.Equals(Tv.Certificate))
            {
                read.Certificate.Dispose();
                return;
            }

            settings = Tv with { Certificate = read.Certificate };
            refusal = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogPairingNotRead(logger, ex, instanceId);
        }
    }

    private async Task<Attempt> ConnectAndServeAsync(CancellationToken ct)
    {
        RemoteLink opened;
        try
        {
            opened = await RemoteLink.ConnectAsync(Tv.Pairing, Ports, Times, Clock, ct).ConfigureAwait(false);
        }
        catch (TvForgotReeveException ex)
        {
            pairingIsCurrent = false;
            await EnsureStillOwnedAsync(ct).ConfigureAwait(false);
            await ReportRefusedAsync(ex.Message, ct).ConfigureAwait(false);
            return Attempt.NotWelcome;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogNotConnected(logger, ex, instanceId, Tv.Host);
            await EnsureStillOwnedAsync(ct).ConfigureAwait(false);
            await ReportLostAsync(
                ex is TvUnreachableException or OtherTvException or TvLinkLostException ? ex.Message : $"Connecting to the TV failed ({ex.GetType().Name}).",
                ct).ConfigureAwait(false);
            return ex is OtherTvException ? Attempt.NotWelcome : Attempt.Failed;
        }

        var since = Clock.GetTimestamp();
        await using (opened.ConfigureAwait(false))
        {
            try
            {
                await EnsureStillOwnedAsync(ct).ConfigureAwait(false);
                await ServeAsync(opened, ct).ConfigureAwait(false);
            }
            finally
            {
                link = null;
                opened.Changed -= Signal;
                wake = NewSignal();
                if (Interlocked.Exchange(ref resyncs, 0) > 0) Signal();
            }
        }

        await EnsureStillOwnedAsync(ct).ConfigureAwait(false);
        var reason = (await opened.Closed.ConfigureAwait(false)).Message;
        LogConnectionLost(logger, instanceId, Tv.Host, reason);
        await ReportLostAsync($"The TV at {Tv.Host} is not connected. {reason} That is normal when it was switched off.", ct).ConfigureAwait(false);
        return Clock.GetElapsedTime(since) >= Pauses.Steady ? Attempt.Steady : Attempt.Failed;
    }

    private async Task ServeAsync(RemoteLink opened, CancellationToken ct)
    {
        opened.Changed += Signal;
        link = opened;
        problem = null;
        refusal = null;
        LogConnected(logger, instanceId, Tv.Host);
        await host.IssueRegistry.ClearIssueAsync(PairingRefusedIssue, ct).ConfigureAwait(false);
        await host.DeviceEvents.DeviceAvailabilityChangedAsync(Tv.DeviceId, true, ct).ConfigureAwait(false);

        AndroidTvRemoteShape? declared = null;
        TvState? published = null;
        var probed = Clock.GetTimestamp();
        while (!opened.Closed.IsCompleted)
        {
            if (Interlocked.Exchange(ref resyncs, 0) > 0) (declared, published) = (null, null);
            var state = opened.State;
            if (state != published) declared = await PublishAsync(opened, state, declared, ct).ConfigureAwait(false);
            published = state;
            await WaitForNewsAsync(opened, Pauses.Probe - Clock.GetElapsedTime(probed), ct).ConfigureAwait(false);
            if (Clock.GetElapsedTime(probed) < Pauses.Probe) continue;
            await EnsureStillOwnedAsync(ct).ConfigureAwait(false);
            probed = Clock.GetTimestamp();
        }
    }

    private async Task WaitForNewsAsync(RemoteLink opened, TimeSpan limit, CancellationToken ct)
    {
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pause = PauseAsync(limit > TimeSpan.Zero ? limit : TimeSpan.Zero, ended.Token);
        await Task.WhenAny(pause, opened.Closed).ConfigureAwait(false);
        await ended.CancelAsync().ConfigureAwait(false);
        await pause.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    private sealed class LeaseLostException : Exception;

    private async Task EnsureStillOwnedAsync(CancellationToken ct)
    {
        if (!await StillOwnedAsync(ct).ConfigureAwait(false)) throw new LeaseLostException();
    }

    private async Task<bool> StillOwnedAsync(CancellationToken ct)
    {
        if (lease is null) return true;
        if (lease.Lost.IsCancellationRequested) return false;
        try
        {
            return await lease.IsStillOwnedAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogLeaseProbeFailed(logger, ex, instanceId);
            return false;
        }
    }

    private async Task<AndroidTvRemoteShape> PublishAsync(RemoteLink opened, TvState state, AndroidTvRemoteShape? declared, CancellationToken ct)
    {
        volumeSeen |= state.HasVolume;
        var shape = new AndroidTvRemoteShape(volumeSeen, opened.Features.HasFlag(TvFeatures.CurrentApp));
        if (shape != declared)
        {
            await host.DeviceEvents.DeviceDiscoveredAsync(AndroidTvRemoteDeviceModel.Discovered(Tv, shape), ct).ConfigureAwait(false);
            await host.DeviceEvents.DeviceCapabilitiesChangedAsync(Tv.DeviceId, AndroidTvRemoteDeviceModel.Descriptor(Tv, shape), ct).ConfigureAwait(false);
        }

        await host.DeviceEvents.DeviceStateChangedAsync(
            Tv.DeviceId, AndroidTvRemoteDeviceModel.Canonical(Tv, state), null, ct).ConfigureAwait(false);
        return shape;
    }

    private async Task ReportLostAsync(string reason, CancellationToken ct)
    {
        problem = reason;
        try
        {
            await host.DeviceEvents.DeviceAvailabilityChangedAsync(Tv.DeviceId, false, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogNotReportedOffline(logger, ex, instanceId);
        }
    }

    private async Task ReportRefusedAsync(string reason, CancellationToken ct)
    {
        await ReportLostAsync(reason, ct).ConfigureAwait(false);
        if (refusal is not null) return;
        await host.IssueRegistry.RaiseIssueAsync(
            PairingRefusedIssue, IssueSeverity.Error, reason,
            fixHint: settingsAccess is null
                ? "Edit the instance, switch Pair again on and enter the code the TV shows."
                : "Pair the TV again. You need to see its screen.",
            repairFlowId: settingsAccess is null ? null : PairAgainFlow.FlowId,
            cancellationToken: ct).ConfigureAwait(false);
        refusal = reason;
        LogRefused(logger, instanceId, reason);
    }

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (settings is null || loop is null) return;
        if (!following)
        {
            Interlocked.Increment(ref resyncs);
            Signal();
            return;
        }

        try
        {
            await ownership!.TriggerResyncOnHolderAsync(Tv.DeviceId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is PluginHolderUnavailableException or PluginHolderCallUnconfirmedException or PluginHolderCallFailedException)
        {
            LogResyncNotForwarded(logger, ex, instanceId);
        }
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        EnsureDevice(deviceSourceId);
        if (following)
        {
            await HolderCommand.SendAsync(
                ct => ownership!.SendDeviceCommandToHolderAsync(Tv.DeviceId, deviceSourceId, command, ct),
                Subject, "the command", cancellationToken).ConfigureAwait(false);
            return;
        }

        await RunCommandAsync(async (commands, ct) =>
        {
            foreach (var step in commands.Plan(command)) await step(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
    {
        EnsureDevice(deviceSourceId);
        var command = AndroidTvRemoteRawCommand.Parse(commandName, payloadJson, Tv.Apps);
        if (following)
        {
            await HolderCommand.SendAsync(
                ct => ownership!.SendDeviceCommandToHolderAsync(Tv.DeviceId, deviceSourceId, commandName, payloadJson, ct),
                Subject, "the command", cancellationToken).ConfigureAwait(false);
            return;
        }

        await RunCommandAsync(command.RunAsync, cancellationToken).ConfigureAwait(false);
    }

    private async Task RunCommandAsync(Func<AndroidTvRemoteCommands, CancellationToken, Task> run, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopped);
        try
        {
            await commandGate.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw NotSentAfterStop();
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stopped.IsCancellationRequested) throw NotSentAfterStop();
        }
        catch
        {
            commandGate.Release();
            throw;
        }

        try
        {
            var open = link ?? throw new InvalidOperationException(
                $"The TV at {RefusalText.Clean(Tv.Host, 60)} is not connected, so the command was not sent. {RefusalText.Clean(problem, 300)}".TrimEnd());
            await run(new AndroidTvRemoteCommands(open, Tv, CommandTimes, Clock), linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            throw new TimeoutException("The command was cut off before the TV confirmed it. It may have been carried out.", ex);
        }
        catch (Exception ex) when (ex is TvLinkLostException or TvForgotReeveException)
        {
            throw new TimeoutException($"The connection to the TV ended before it confirmed the command. It may have been carried out. {ex.Message}", ex);
        }
        finally
        {
            commandGate.Release();
        }
    }

    private static InvalidOperationException NotSentAfterStop() => new("The Android TV plugin was stopped, so the command was not sent.");

    private void EnsureDevice(string deviceSourceId)
    {
        if (settings is null) throw new InvalidOperationException($"The plugin is not configured: {configurationError}");
        if (loop is null || stopped.IsCancellationRequested) throw new InvalidOperationException("The Android TV plugin is not running.");
        if (!string.Equals(deviceSourceId, Tv.DeviceId, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"This instance controls the TV '{RefusalText.Clean(Tv.DeviceId, 80)}', not '{RefusalText.Clean(deviceSourceId, 80)}'.");
    }

    public PluginHealthReport GetHealth()
    {
        var now = Clock.GetUtcNow();
        if (settings is null) return new PluginHealthReport(PluginHealthStatus.NotConfigured, configurationError, now);
        if (link is { } open)
            return new PluginHealthReport(PluginHealthStatus.Healthy, open.State.IsOn is true ? "The TV is on." : "The TV is connected and in standby.", now);
        if (following)
            return new PluginHealthReport(PluginHealthStatus.Healthy, "Another replica holds the connection to the TV, or none does yet.", now);
        if (refusal is not null) return new PluginHealthReport(PluginHealthStatus.Unhealthy, problem ?? refusal, now);
        return problem is null
            ? new PluginHealthReport(PluginHealthStatus.Unknown, "Connecting to the TV.", now)
            : new PluginHealthReport(PluginHealthStatus.Degraded, problem, now);
    }

    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct)
    {
        var open = link;
        IReadOnlyDictionary<string, object?> data = new Dictionary<string, object?>
        {
            ["host"] = settings?.Host,
            ["model"] = settings?.Model,
            ["connected"] = open is not null,
            ["following"] = following,
            ["features"] = open?.Features.ToString(),
            ["isOn"] = open?.State.IsOn,
            ["volumeLevel"] = open?.State.Level.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["volumeMax"] = open?.State.MaxLevel.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["commandsRefused"] = open?.State.Refusals,
            ["namedApps"] = settings?.Apps.Count,
            ["pairingRefused"] = refusal is not null,
            ["problem"] = problem,
        };
        return Task.FromResult(data);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (!stopped.IsCancellationRequested) await stopping.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (loop is not null) await loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1) return;
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        settings?.Certificate.Dispose();
        stopping.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "[androidtv-remote:{Id}] {Reason} The plugin does not start.")]
    private static partial void LogNotStarted(ILogger logger, Guid id, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "[androidtv-remote:{Id}] connected to the TV at {Host}.")]
    private static partial void LogConnected(ILogger logger, Guid id, string host);

    [LoggerMessage(Level = LogLevel.Information, Message = "[androidtv-remote:{Id}] the connection to the TV at {Host} ended: {Reason}")]
    private static partial void LogConnectionLost(ILogger logger, Guid id, string host, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[androidtv-remote:{Id}] connecting to the TV at {Host} failed.")]
    private static partial void LogNotConnected(ILogger logger, Exception exception, Guid id, string host);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[androidtv-remote:{Id}] {Reason}")]
    private static partial void LogRefused(ILogger logger, Guid id, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "[androidtv-remote:{Id}] reporting the TV to Reeve failed; connecting again later.")]
    private static partial void LogUnexpected(ILogger logger, Exception exception, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[androidtv-remote:{Id}] reporting the TV offline failed; the next attempt reports it again.")]
    private static partial void LogNotReportedOffline(ILogger logger, Exception exception, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[androidtv-remote:{Id}] the saved pairing could not be read; using the one from the start of the plugin.")]
    private static partial void LogPairingNotRead(ILogger logger, Exception exception, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[androidtv-remote:{Id}] asking for the connection lease failed; asking again as a follower.")]
    private static partial void LogLeaseNotAcquired(ILogger logger, Exception exception, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[androidtv-remote:{Id}] releasing the connection lease failed; it expires by itself.")]
    private static partial void LogLeaseNotReleased(ILogger logger, Exception exception, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[androidtv-remote:{Id}] the lease probe failed; treating the lease as lost.")]
    private static partial void LogLeaseProbeFailed(ILogger logger, Exception exception, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[androidtv-remote:{Id}] the connection lease was lost; closing the connection so a peer can take the TV.")]
    private static partial void LogLeaseLost(ILogger logger, Guid id);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[androidtv-remote:{Id}] the resync was not forwarded to the replica that holds the connection.")]
    private static partial void LogResyncNotForwarded(ILogger logger, Exception exception, Guid id);
}
