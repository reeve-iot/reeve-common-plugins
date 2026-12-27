using AppleTvControlLibrary.Mrp.Protocol;
using AppleTvControlLibrary.Mrp.RemoteControl;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAbstractions.Repairs;
using Reeve.Plugins.AppleTv.Links;
using Reeve.Plugins.Shared;
using CompanionProtocolException = AppleTvControlLibrary.Protocol.ProtocolException;

namespace Reeve.Plugins.AppleTv;

internal sealed partial class AppleTvPlugin : IInputPlugin, IPluginDiagnostics
{
    internal const string PairingRefusedIssue = "PAIRING_REFUSED";
    internal const string NeedsAirPlay =
        "This needs the AirPlay pairing, which this instance does not have. Edit the instance and pair it with Now playing switched on.";

    private const string StoppedBeforeSending = "The Apple TV plugin was stopped, so the command was not sent.";
    private const string CompanionErrorAnswer = "Command failed:";

    private readonly Guid instanceId;
    private readonly IPluginHostServices host;
    private readonly ILogger logger;
    private readonly IPluginConnectionOwnership? ownership;
    private readonly AppleTvSettings? settings;
    private readonly string? configurationError;
    private readonly SemaphoreSlim commandGate = new(1, 1);
    private readonly CancellationTokenSource stopping = new();

    private Task? loop;
    private volatile AppleTvSession? session;
    private volatile string? problem;
    private volatile string? refusal;
    private volatile bool following;
    private IPluginConnectionLease? lease;
    private int resyncs;
    private volatile TaskCompletionSource wake = NewSignal();
    private bool volumeSeen;
    private int disposed;

    internal IAppleTvConnector Connector { get; init; } = new AppleTvConnector();
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    internal TimeSpan ProbeInterval { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan LeaseRetryInterval { get; init; } = TimeSpan.FromSeconds(15);
    internal TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(2);
    internal TimeSpan FirstReconnectDelay { get; init; } = TimeSpan.FromSeconds(15);
    internal TimeSpan LongestReconnectDelay { get; init; } = TimeSpan.FromMinutes(5);

    public AppleTvPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        this.instanceId = instanceId;
        this.host = host;
        logger = host.Logger;
        ownership = host.TryGet<IPluginConnectionOwnership>();
        following = ownership is not null;
        _ = AppleTvSettings.TryParse(config, out settings, out configurationError);
    }

    public bool SupportsTypedCommands => true;

    private string Subject => $"the connection to the Apple TV at {settings!.Host}";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (settings is null)
        {
            LogNotStarted(logger, instanceId, configurationError!);
            return Task.CompletedTask;
        }

        loop = Task.Run(() => RunAsync(settings, stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task RunAsync(AppleTvSettings device, CancellationToken ct)
    {
        var delay = FirstReconnectDelay;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var outcome = await AttemptAsync(device, ct).ConfigureAwait(false);
                var wait = outcome switch
                {
                    HoldOutcome.NoLease => LeaseRetryInterval,
                    HoldOutcome.Failed => delay,
                    _ => ReconnectDelay,
                };
                delay = outcome is HoldOutcome.Failed ? Min(delay * 2, LongestReconnectDelay) : FirstReconnectDelay;
                await WaitForNextAttemptAsync(Jittered(wait), ct).ConfigureAwait(false);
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

    private enum HoldOutcome { NoLease, Failed, Ended }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static TimeSpan Jittered(TimeSpan delay) => delay + (delay * (Random.Shared.NextDouble() / 2));

    private async Task<bool> PauseAsync(TimeSpan delay, CancellationToken ct)
    {
        var signal = wake;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await Task.WhenAny(Task.Delay(delay, Clock, limit.Token), signal.Task).ConfigureAwait(false);
        await limit.CancelAsync().ConfigureAwait(false);
        if (!signal.Task.IsCompleted) return false;
        Interlocked.CompareExchange(ref wake, NewSignal(), signal);
        return true;
    }

    private async Task WaitForNextAttemptAsync(TimeSpan delay, CancellationToken ct)
    {
        var end = Clock.GetUtcNow() + delay;
        while (end - Clock.GetUtcNow() is { Ticks: > 0 } left)
        {
            bool woken;
            using (var held = Held(ct))
                woken = await PauseAsync(lease is null ? left : Min(left, ProbeInterval), held.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (woken) return;
            if (await StillOwnedAsync(ct).ConfigureAwait(false)) continue;

            LogLeaseLost(logger, instanceId);
            await ReleaseLeaseAsync().ConfigureAwait(false);
            end = Clock.GetUtcNow() + Jittered(LeaseRetryInterval);
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Signal() => wake.TrySetResult();

    private CancellationTokenSource Held(CancellationToken ct) =>
        CancellationTokenSource.CreateLinkedTokenSource(ct, lease?.Lost ?? CancellationToken.None);

    private async Task<bool> AcquireLeaseAsync(AppleTvSettings device, CancellationToken ct)
    {
        if (ownership is null || lease is not null) return true;
        try
        {
            lease = await ownership.TryAcquireAsync(device.DeviceId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogLeaseNotAcquired(logger, ex, instanceId);
        }

        if (lease is null) return false;
        problem = null;
        refusal = null;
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

    private async Task<HoldOutcome> AttemptAsync(AppleTvSettings device, CancellationToken ct)
    {
        if (!await AcquireLeaseAsync(device, ct).ConfigureAwait(false)) return HoldOutcome.NoLease;
        using var held = Held(ct);
        try
        {
            return await ConnectAndServeAsync(device, held.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is LeaseLostException || (ex is OperationCanceledException && held.IsCancellationRequested))
        {
            ct.ThrowIfCancellationRequested();
            LogLeaseLost(logger, instanceId);
            await ReleaseLeaseAsync().ConfigureAwait(false);
            return HoldOutcome.NoLease;
        }
        catch (Exception ex)
        {
            LogUnexpected(logger, ex, instanceId);
            await ReportLostAsync(device, $"Reporting the Apple TV to Reeve failed ({ex.GetType().Name}). The log has the reason.", ct)
                .ConfigureAwait(false);
            return HoldOutcome.Failed;
        }
    }

    private async Task<HoldOutcome> ConnectAndServeAsync(AppleTvSettings device, CancellationToken ct)
    {
        AppleTvSession opened;
        try
        {
            opened = await Connector.ConnectAsync(device, ct).ConfigureAwait(false);
        }
        catch (AppleTvPairingRefusedException ex)
        {
            await EnsureStillOwnedAsync(ct).ConfigureAwait(false);
            await ReportRefusedAsync(device, ex.Message, ct).ConfigureAwait(false);
            return HoldOutcome.Failed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogNotConnected(logger, ex, instanceId, device.Host);
            await EnsureStillOwnedAsync(ct).ConfigureAwait(false);
            await ReportLostAsync(device, ex is AppleTvUnreachableException ? ex.Message : $"Connecting to the Apple TV failed ({ex.GetType().Name}).", ct)
                .ConfigureAwait(false);
            return HoldOutcome.Failed;
        }

        await using (opened.ConfigureAwait(false))
        {
            try
            {
                await EnsureStillOwnedAsync(ct).ConfigureAwait(false);
                await ServeAsync(device, opened, ct).ConfigureAwait(false);
            }
            finally
            {
                session = null;
                Unsubscribe(opened);
            }
        }

        await EnsureStillOwnedAsync(ct).ConfigureAwait(false);
        LogConnectionLost(logger, instanceId, device.Host);
        await ReportLostAsync(device, $"The Apple TV at {device.Host} closed the connection.", ct).ConfigureAwait(false);
        return HoldOutcome.Ended;
    }

    private async Task ServeAsync(AppleTvSettings device, AppleTvSession opened, CancellationToken ct)
    {
        opened.Companion.Changed += Signal;
        if (opened.NowPlaying is { } nowPlaying) nowPlaying.Changed += Signal;
        session = opened;
        problem = null;
        refusal = null;
        LogConnected(logger, instanceId, device.Host);
        await host.IssueRegistry.ClearIssueAsync(PairingRefusedIssue, ct).ConfigureAwait(false);
        await host.DeviceEvents.DeviceAvailabilityChangedAsync(device.DeviceId, true, ct).ConfigureAwait(false);

        AppleTvShape? declared = null;
        var nextProbe = Clock.GetUtcNow() + ProbeInterval;
        while (!opened.Closed.IsCompleted)
        {
            if (Interlocked.Exchange(ref resyncs, 0) > 0) await opened.Companion.ReadAppsAsync(ct).ConfigureAwait(false);
            declared = await PublishAsync(device, opened, declared, ct).ConfigureAwait(false);
            await WaitForNewsAsync(opened, nextProbe - Clock.GetUtcNow(), ct).ConfigureAwait(false);
            if (Clock.GetUtcNow() < nextProbe) continue;
            await EnsureStillOwnedAsync(ct).ConfigureAwait(false);
            nextProbe = Clock.GetUtcNow() + ProbeInterval;
        }
    }

    private void Unsubscribe(AppleTvSession opened)
    {
        opened.Companion.Changed -= Signal;
        if (opened.NowPlaying is { } nowPlaying) nowPlaying.Changed -= Signal;
        wake = NewSignal();
    }

    private async Task WaitForNewsAsync(AppleTvSession opened, TimeSpan limit, CancellationToken ct)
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

    private async Task<AppleTvShape> PublishAsync(AppleTvSettings device, AppleTvSession opened, AppleTvShape? declared, CancellationToken ct)
    {
        var reading = AppleTvReading.Of(opened);
        volumeSeen |= reading.Volume is not null;
        var shape = new AppleTvShape([.. AppleTvDeviceModel.AppIdsByName(reading.Apps).Keys], volumeSeen, opened.NowPlaying is not null);
        if (shape != declared)
        {
            await host.DeviceEvents.DeviceDiscoveredAsync(AppleTvDeviceModel.Discovered(device.DeviceId, device.Name, shape), ct).ConfigureAwait(false);
            await host.DeviceEvents.DeviceCapabilitiesChangedAsync(device.DeviceId, AppleTvDeviceModel.Descriptor(shape), ct).ConfigureAwait(false);
        }

        await host.DeviceEvents.DeviceStateChangedAsync(
            device.DeviceId, AppleTvDeviceModel.Canonical(device.DeviceId, device.Name, reading), null, ct).ConfigureAwait(false);
        return shape;
    }

    private async Task ReportLostAsync(AppleTvSettings device, string reason, CancellationToken ct)
    {
        problem = reason;
        try
        {
            await host.DeviceEvents.DeviceAvailabilityChangedAsync(device.DeviceId, false, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogNotReportedOffline(logger, ex, instanceId);
        }
    }

    private async Task ReportRefusedAsync(AppleTvSettings device, string reason, CancellationToken ct)
    {
        await ReportLostAsync(device, reason, ct).ConfigureAwait(false);
        if (refusal is not null) return;
        await host.IssueRegistry.RaiseIssueAsync(
            PairingRefusedIssue, IssueSeverity.Error, reason,
            fixHint: "Edit the instance to pair the Apple TV again. You need to see its screen.", cancellationToken: ct).ConfigureAwait(false);
        refusal = reason;
        LogRefused(logger, instanceId, reason);
    }

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (!following)
        {
            Interlocked.Increment(ref resyncs);
            Signal();
            return;
        }

        try
        {
            await ownership!.TriggerResyncOnHolderAsync(settings!.DeviceId, cancellationToken).ConfigureAwait(false);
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
                ct => ownership!.SendDeviceCommandToHolderAsync(settings!.DeviceId, deviceSourceId, command, ct),
                Subject, "the command", cancellationToken).ConfigureAwait(false);
            return;
        }

        await RunCommandAsync(async (open, ct) =>
        {
            foreach (var step in AppleTvCommandPlan.For(command, open)) await step(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
    {
        EnsureDevice(deviceSourceId);
        var command = AppleTvRawCommand.Parse(commandName, payloadJson);
        if (command.NeedsNowPlaying && settings!.AirPlayCredentials is null) throw new InvalidOperationException(NeedsAirPlay);
        if (following)
        {
            await HolderCommand.SendAsync(
                ct => ownership!.SendDeviceCommandToHolderAsync(settings!.DeviceId, deviceSourceId, commandName, payloadJson, ct),
                Subject, "the command", cancellationToken).ConfigureAwait(false);
            return;
        }

        await RunCommandAsync(command.RunAsync, cancellationToken).ConfigureAwait(false);
    }

    private async Task RunCommandAsync(Func<AppleTvSession, CancellationToken, Task> run, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping.Token);
        try
        {
            await commandGate.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(StoppedBeforeSending);
        }

        if (cancellationToken.IsCancellationRequested || stopping.IsCancellationRequested)
        {
            commandGate.Release();
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException(StoppedBeforeSending);
        }

        try
        {
            var open = session ?? throw new InvalidOperationException(
                $"The Apple TV at {settings!.Host} is not connected, so the command was not sent. {problem}".TrimEnd());
            await run(open, linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsRejection(ex))
        {
            throw new InvalidOperationException($"The Apple TV refused the command: {ex.Message}", ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new TimeoutException("The command was cut off before the Apple TV confirmed it. It may have been carried out.", ex);
        }
        catch (Exception ex) when (ex is CompanionProtocolException or MrpProtocolException or IOException or ObjectDisposedException)
        {
            throw new TimeoutException($"The Apple TV did not confirm the command. It may have been carried out. {ex.Message}", ex);
        }
        finally
        {
            commandGate.Release();
        }
    }

    private static bool IsRejection(Exception ex) =>
        ex is MrpCommandException
        || (ex is CompanionProtocolException && ex.Message.Contains(CompanionErrorAnswer, StringComparison.Ordinal));

    private void EnsureDevice(string deviceSourceId)
    {
        if (settings is null) throw new InvalidOperationException($"The plugin is not configured: {configurationError}");
        if (loop is null || stopping.IsCancellationRequested) throw new InvalidOperationException("The Apple TV plugin is not running.");
        if (!string.Equals(deviceSourceId, settings.DeviceId, StringComparison.Ordinal))
            throw new InvalidOperationException($"This instance controls the Apple TV '{settings.DeviceId}', not '{deviceSourceId}'.");
    }

    public PluginHealthReport GetHealth()
    {
        var now = Clock.GetUtcNow();
        if (settings is null) return new PluginHealthReport(PluginHealthStatus.NotConfigured, configurationError, now);
        if (session is not null) return new PluginHealthReport(PluginHealthStatus.Healthy, "The Apple TV is connected.", now);
        if (following)
            return new PluginHealthReport(PluginHealthStatus.Healthy, "Another replica holds the connection to the Apple TV, or none does yet.", now);
        if (refusal is not null) return new PluginHealthReport(PluginHealthStatus.Unhealthy, problem ?? refusal, now);
        return problem is null
            ? new PluginHealthReport(PluginHealthStatus.Unknown, "Connecting to the Apple TV.", now)
            : new PluginHealthReport(PluginHealthStatus.Degraded, problem, now);
    }

    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct)
    {
        var open = session;
        IReadOnlyDictionary<string, object?> data = new Dictionary<string, object?>
        {
            ["host"] = settings?.Host,
            ["connected"] = open is not null,
            ["following"] = following,
            ["nowPlayingPaired"] = settings?.AirPlayCredentials is not null,
            ["systemStatus"] = open?.Companion.Status.ToString(),
            ["appCount"] = open?.Companion.Apps.Count,
            ["companionVolume"] = open?.Companion.Volume is not null,
            ["airPlayVolume"] = open?.NowPlaying?.Read().Volume is not null,
            ["problem"] = problem,
        };
        return Task.FromResult(data);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await stopping.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (loop is not null) await loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1) return;
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        stopping.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "[apple-tv:{Id}] {Reason} The plugin does not start.")]
    private static partial void LogNotStarted(ILogger logger, Guid id, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "[apple-tv:{Id}] connected to the Apple TV at {Host}.")]
    private static partial void LogConnected(ILogger logger, Guid id, string host);

    [LoggerMessage(Level = LogLevel.Information, Message = "[apple-tv:{Id}] the Apple TV at {Host} closed the connection; connecting again.")]
    private static partial void LogConnectionLost(ILogger logger, Guid id, string host);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[apple-tv:{Id}] connecting to the Apple TV at {Host} failed.")]
    private static partial void LogNotConnected(ILogger logger, Exception exception, Guid id, string host);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[apple-tv:{Id}] {Reason}")]
    private static partial void LogRefused(ILogger logger, Guid id, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "[apple-tv:{Id}] reporting the Apple TV to Reeve failed; connecting again later.")]
    private static partial void LogUnexpected(ILogger logger, Exception exception, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[apple-tv:{Id}] reporting the Apple TV offline failed; the next attempt reports it again.")]
    private static partial void LogNotReportedOffline(ILogger logger, Exception exception, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[apple-tv:{Id}] asking for the connection lease failed; asking again as a follower.")]
    private static partial void LogLeaseNotAcquired(ILogger logger, Exception exception, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[apple-tv:{Id}] releasing the connection lease failed; it expires by itself.")]
    private static partial void LogLeaseNotReleased(ILogger logger, Exception exception, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[apple-tv:{Id}] the lease probe failed; treating the lease as lost.")]
    private static partial void LogLeaseProbeFailed(ILogger logger, Exception exception, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[apple-tv:{Id}] the connection lease was lost; closing the connection so a peer can take the Apple TV.")]
    private static partial void LogLeaseLost(ILogger logger, Guid id);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[apple-tv:{Id}] the resync was not forwarded to the replica that holds the connection.")]
    private static partial void LogResyncNotForwarded(ILogger logger, Exception exception, Guid id);
}
