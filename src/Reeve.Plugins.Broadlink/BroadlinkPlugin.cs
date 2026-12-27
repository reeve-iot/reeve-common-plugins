using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Plugins.Broadlink.Actions;
using Reeve.Plugins.Broadlink.Canonical;
using Reeve.Plugins.Broadlink.Codes;
using Reeve.Plugins.Broadlink.Devices;
using Reeve.Plugins.Broadlink.Protocol;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.Broadlink;

internal sealed partial class BroadlinkPlugin : IInputPlugin, IInstanceActionFlowProvider
{
    internal const string FollowerNote = "follower — another replica holds the device connection";
    internal const string LockedMessage =
        "The device is locked. Open the Broadlink app, select the device, turn off 'Lock device' in its properties, then wait for the next poll.";

    internal const string NoSignalYet = "No radio signal was found yet. Keep holding the button and continue.";
    internal const string NoCodeYet = "No code was received yet. Press the button on your remote and continue.";

    private const string ActionAddress = "broadlink-instance-action";
    private const double TemperatureGlitch = -7;
    private const double TemperatureGlitchTolerance = 3;
    private const double TemperatureResolution = 0.01;

    private readonly Guid instanceId;
    private readonly IPluginHostServices host;
    private readonly ILogger logger;
    private readonly IPluginConnectionOwnership? ownership;
    private readonly BroadlinkCodeStore? codeStore;
    private readonly BroadlinkConfig? config;
    private readonly string? configError;
    private readonly SemaphoreSlim work = new(1, 1);
    private readonly Lock healthGate = new();
    private readonly HashSet<string> metrics = new(StringComparer.Ordinal);

    private CancellationTokenSource? lifetimeCts;
    private Task? workerTask;
    private IPluginConnectionLease? lease;
    private BroadlinkSession? session;
    private BroadlinkDevice? device;
    private SortedDictionary<string, byte[]> codes = new(StringComparer.Ordinal);
    private string? sourceId;
    private string friendlyName = "Broadlink device";
    private volatile TaskCompletionSource wake = NewSignal();
    private volatile bool codesLoaded;
    private volatile bool descriptorStale = true;
    private bool? online;
    private double? lastTemperature;
    private DateTimeOffset? lastHeartbeat;
    private double? learningMegahertz;

    private PluginHealthStatus problemStatus;
    private string? problem;
    private DateTimeOffset? lastSuccessfulPoll;

    private volatile bool started;
    private volatile bool isLeader;
    private volatile bool following;

    public BroadlinkPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        this.instanceId = instanceId;
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        logger = host.Logger;
        ownership = host.TryGet<IPluginConnectionOwnership>();
        if (host.TryGet<IObjectStorageAccess>()?.Storage is { } storage)
        {
            codeStore = new BroadlinkCodeStore(storage, instanceId);
        }

        try
        {
            this.config = BroadlinkConfig.Parse(config, logger);
        }
        catch (ArgumentException ex)
        {
            configError = ex.Message;
        }

        InstanceActionFlows =
        [
            new BroadlinkLearnActionFlow(this),
            new BroadlinkDeleteCodeActionFlow(this),
        ];
    }

    public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows { get; }

    public bool SupportsTypedCommands => true;

    internal Func<IPEndPoint, IBroadlinkTransport> TransportFactory { get; set; } = endPoint => new BroadlinkUdpTransport(endPoint);

    internal TimeProvider Time { get; set; } = TimeProvider.System;

    internal TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(5);

    internal TimeSpan FollowerRetryInterval { get; set; } = TimeSpan.FromSeconds(15);

    internal TimeSpan ReconnectBackoffMin { get; set; } = TimeSpan.FromSeconds(2);

    internal TimeSpan ReconnectBackoffMax { get; set; } = TimeSpan.FromSeconds(60);

    internal TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(10);

    internal TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromMinutes(2);

    internal TimeSpan LearnWait { get; set; } = TimeSpan.FromSeconds(8);

    internal TimeSpan LearnPollInterval { get; set; } = TimeSpan.FromSeconds(1);

    internal bool IsFollower => following;

    internal bool KnowsCodes => codesLoaded;

    internal IReadOnlyCollection<string> GetCodeNames()
    {
        lock (healthGate)
        {
            return codes.Keys.ToArray();
        }
    }

    internal TimeSpan? PollIntervalOverride { get; set; }

    private TimeSpan PollInterval =>
        PollIntervalOverride
        ?? config!.PollInterval
        ?? (device is { } current && BroadlinkMapper.KindOf(current.Family) == BroadlinkKind.Sensor
            ? TimeSpan.FromSeconds(10)
            : TimeSpan.FromSeconds(60));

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

        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lifetimeCts = cts;
        started = true;
        workerTask = Task.Run(() => RunAsync(cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        started = false;
        if (lifetimeCts is not null)
        {
            await lifetimeCts.CancelAsync().ConfigureAwait(false);
        }

        await DropSessionAsync().ConfigureAwait(false);

        if (workerTask is not null)
        {
            try
            {
                await workerTask.WaitAsync(StopTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                logger.LogWarning("The Broadlink worker did not finish within the timeout; releasing resources anyway.");
            }

            workerTask = null;
        }

        await ReleaseLeaseAsync().ConfigureAwait(false);
        Interlocked.Exchange(ref lifetimeCts, null)?.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None).ConfigureAwait(false);

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (ownership is not null && following)
        {
            await HolderCommand.SendAsync(
                ct => ownership.TriggerResyncOnHolderAsync(config!.LeaseResourceId, ct),
                "the Broadlink device connection", "the resync", cancellationToken).ConfigureAwait(false);
            return;
        }

        descriptorStale = true;
        try
        {
            await WithDeviceAsync(
                () => device is { } current ? ReadAndPublishAsync(current, cancellationToken) : Task.CompletedTask,
                cancellationToken).ConfigureAwait(false);
        }
        catch (BroadlinkReplacedException ex)
        {
            logger.LogWarning("{Reason} The plugin connects to it now.", ex.Message);
        }
    }

    public PluginHealthReport GetHealth()
    {
        var now = Time.GetUtcNow();
        if (config is null)
        {
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, configError, now);
        }

        if (!started)
        {
            return new PluginHealthReport(PluginHealthStatus.Unknown, "Not started.", now);
        }

        if (!isLeader)
        {
            return following
                ? new PluginHealthReport(PluginHealthStatus.Healthy, FollowerNote, now)
                : new PluginHealthReport(PluginHealthStatus.Unknown, "Starting.", now);
        }

        lock (healthGate)
        {
            if (problem is not null)
            {
                return new PluginHealthReport(problemStatus, problem, now);
            }

            return lastSuccessfulPoll is null
                ? new PluginHealthReport(PluginHealthStatus.Unknown, "Connecting to the device.", now)
                : new PluginHealthReport(PluginHealthStatus.Healthy, null, now);
        }
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        RequireConfigured();

        var switches = ParseSwitches(command);

        if (ownership is not null && !isLeader)
        {
            await ForwardAsync(
                ct => ownership.SendDeviceCommandToHolderAsync(config!.LeaseResourceId, deviceSourceId, command, ct),
                BroadlinkHolderFailure.ExplainSwitch, cancellationToken).ConfigureAwait(false);
            return;
        }

        var switched = 0;
        await CommandAsync(async current =>
        {
            RequireAddressed(deviceSourceId);
            EnsureSocketsExist(current.Family, switches);
            foreach (var (channel, on) in switches)
            {
                await current.SetChannelAsync(channel, on, cancellationToken).ConfigureAwait(false);
                switched++;
            }

            await RefreshAfterCommandAsync(current, cancellationToken).ConfigureAwait(false);
        }, () => switched > 0 ? $" {switched} of {switches.Count} sockets had already switched." : string.Empty, cancellationToken).ConfigureAwait(false);
    }

    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
    {
        RequireConfigured();
        var request = BroadlinkRawCommand.Parse(commandName, payloadJson);
        if (request.Operation != BroadlinkRawOperation.Send && deviceSourceId != ActionAddress)
        {
            throw new NotSupportedException("Codes are learned and deleted only through the actions of the plugin instance.");
        }

        return RunRawAsync(deviceSourceId, request, cancellationToken);
    }

    internal Task RunInternalAsync(BroadlinkRawCommand request, CancellationToken cancellationToken)
    {
        RequireConfigured();
        return RunRawAsync(ActionAddress, request, cancellationToken);
    }

    private async Task RunRawAsync(string deviceSourceId, BroadlinkRawCommand request, CancellationToken cancellationToken)
    {
        if (ownership is not null && !isLeader)
        {
            await ForwardAsync(
                ct => ownership.SendDeviceCommandToHolderAsync(
                    config!.LeaseResourceId, deviceSourceId, request.CommandName, request.PayloadJson, ct),
                reasonCode => BroadlinkHolderFailure.Explain(request.Operation, reasonCode), cancellationToken).ConfigureAwait(false);
            return;
        }

        await CommandAsync(async current =>
        {
            if (request.Operation == BroadlinkRawOperation.Send)
            {
                RequireAddressed(deviceSourceId);
            }

            if (BroadlinkMapper.KindOf(current.Family) != BroadlinkKind.Remote)
            {
                throw new NotSupportedException("Only a Broadlink universal remote sends and learns codes.");
            }

            await ExecuteRawAsync(current, request, cancellationToken).ConfigureAwait(false);
        }, () => string.Empty, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ForwardAsync(
        Func<CancellationToken, Task> sendToHolder, Func<string, string?> explain, CancellationToken cancellationToken)
    {
        try
        {
            await HolderCommand.SendAsync(
                sendToHolder, "the Broadlink device connection", "the command", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (
            ex.InnerException is PluginHolderCallFailedException failure && explain(failure.ReasonCode) is { } explanation)
        {
            throw new InvalidOperationException(explanation, ex);
        }
    }

    private async Task CommandAsync(
        Func<BroadlinkDevice, Task> command, Func<string> alreadyDone, CancellationToken cancellationToken)
    {
        try
        {
            await WithDeviceAsync(() => command(RequireConnected()), cancellationToken).ConfigureAwait(false);
        }
        catch (BroadlinkReplacedException ex)
        {
            throw new InvalidOperationException($"{ex.Message} Nothing was sent to it.{alreadyDone()}", ex);
        }
        catch (Exception ex) when (ex is BroadlinkTimeoutException or ObjectDisposedException
            or SocketException { SocketErrorCode: SocketError.OperationAborted })
        {
            wake.TrySetResult();
            throw new TimeoutException("The Broadlink device did not confirm the command. It may have been executed." + alreadyDone(), ex);
        }
        catch (BroadlinkException ex) when (alreadyDone().Length > 0)
        {
            wake.TrySetResult();
            throw new InvalidOperationException(ex.Message + alreadyDone(), ex);
        }
    }

    private async Task WithDeviceAsync(Func<Task> use, CancellationToken cancellationToken)
    {
        await work.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await use().ConfigureAwait(false);
        }
        catch (BroadlinkReplacedException)
        {
            await DropReplacedAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            work.Release();
        }
    }

    private async Task ExecuteRawAsync(BroadlinkDevice current, BroadlinkRawCommand request, CancellationToken ct)
    {
        switch (request.Operation)
        {
            case BroadlinkRawOperation.Send:
            {
                var packets = request.Sends.Select(ResolveCode).ToList();
                if (!BroadlinkMapper.HasRadio(current.Family) && packets.Exists(packet => BroadlinkCodes.IsRadioCode(packet)))
                {
                    throw new NotSupportedException("This remote has no radio; it sends infrared codes only.");
                }

                foreach (var packet in packets)
                {
                    await current.SendCodeAsync(packet, ct).ConfigureAwait(false);
                }

                break;
            }
            case BroadlinkRawOperation.LearnStart:
                await StartLearningAsync(current, request, ct).ConfigureAwait(false);
                break;
            case BroadlinkRawOperation.LearnSweepCheck:
                await AskRemoteAsync(() => CheckSweepAsync(current, ct)).ConfigureAwait(false);
                break;
            case BroadlinkRawOperation.LearnCapture:
                await AskRemoteAsync(() => CaptureAsync(current, request, ct)).ConfigureAwait(false);
                break;
            case BroadlinkRawOperation.LearnCancel:
                await current.CancelLearningAsync(ct).ConfigureAwait(false);
                break;
            case BroadlinkRawOperation.DeleteCode:
                await DeleteCodeAsync(current, request, ct).ConfigureAwait(false);
                break;
            default:
                throw new NotSupportedException($"Unknown Broadlink command '{request.CommandName}'.");
        }
    }

    private static async Task AskRemoteAsync(Func<Task> ask)
    {
        try
        {
            await ask().ConfigureAwait(false);
        }
        catch (BroadlinkTimeoutException ex)
        {
            throw new InvalidOperationException($"{ex.Message} Check that the remote is powered and connected, then continue.", ex);
        }
    }

    private async Task AuditAsync(string action, BroadlinkRawCommand request, CancellationToken ct)
    {
        try
        {
            await host.AuditSink.WriteAsync(
                action, "PluginInstance", actorUserId: request.ActorUserId, metadata: new CodeAudit(request.Name!),
                cancellationToken: ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The audit entry {Action} for the code '{Name}' could not be written; the change itself is done.", action, request.Name);
        }
    }

    private byte[] ResolveCode(BroadlinkSend send)
    {
        if (send.Packet is not null)
        {
            return send.Packet;
        }

        return codes.TryGetValue(send.Name!, out var stored)
            ? stored
            : throw new ArgumentException($"No learned code is named '{send.Name}'. Learn it first with the 'Learn a code' action.");
    }

    private async Task StartLearningAsync(BroadlinkDevice current, BroadlinkRawCommand request, CancellationToken ct)
    {
        RequireCodeStore();
        if (codes.ContainsKey(request.Name!))
        {
            throw new ArgumentException($"A code named '{request.Name}' exists already. Delete it first or choose another name.");
        }

        if (codes.Count >= BroadlinkCodeStore.MaxCodes)
        {
            throw new InvalidOperationException($"This remote already holds {BroadlinkCodeStore.MaxCodes} codes, the most it keeps. Delete one first.");
        }

        if (!request.Radio)
        {
            await current.EnterLearningAsync(ct).ConfigureAwait(false);
            return;
        }

        if (!BroadlinkMapper.HasRadio(current.Family))
        {
            throw new NotSupportedException("This remote has no radio; it learns infrared codes only.");
        }

        learningMegahertz = null;
        if (request.Megahertz is { } megahertz)
        {
            await ListenForRadioAsync(current, megahertz, ct).ConfigureAwait(false);
        }
        else
        {
            await current.SweepFrequencyAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task ListenForRadioAsync(BroadlinkDevice current, double megahertz, CancellationToken ct)
    {
        await current.FindRfPacketAsync(megahertz, ct).ConfigureAwait(false);
        learningMegahertz = megahertz;
    }

    private async Task CheckSweepAsync(BroadlinkDevice current, CancellationToken ct)
    {
        using var window = new CancellationTokenSource(LearnWait, Time);
        while (true)
        {
            var (found, megahertz) = await current.CheckFrequencyAsync(ct).ConfigureAwait(false);
            if (found)
            {
                await ListenForRadioAsync(current, megahertz, ct).ConfigureAwait(false);
                return;
            }

            if (!await WaitWithinAsync(window, ct).ConfigureAwait(false))
            {
                throw new TimeoutException(NoSignalYet);
            }
        }
    }

    private async Task CaptureAsync(BroadlinkDevice current, BroadlinkRawCommand request, CancellationToken ct)
    {
        var store = RequireCodeStore();
        using var window = new CancellationTokenSource(LearnWait, Time);
        while (true)
        {
            if (await current.CheckDataAsync(ct).ConfigureAwait(false) is { } packet)
            {
                var updated = new SortedDictionary<string, byte[]>(codes, StringComparer.Ordinal) { [request.Name!] = packet };
                await store.SaveAsync(updated, ct).ConfigureAwait(false);
                ReplaceCodes(updated);
                await AuditAsync("BroadlinkCodeLearned", request, ct).ConfigureAwait(false);
                await RefreshAfterCommandAsync(current, ct).ConfigureAwait(false);
                return;
            }

            if (!await WaitWithinAsync(window, ct).ConfigureAwait(false))
            {
                await ListenAgainAsync(current, request.Radio, ct).ConfigureAwait(false);
                throw new TimeoutException(NoCodeYet);
            }
        }
    }

    private async Task ListenAgainAsync(BroadlinkDevice current, bool radio, CancellationToken ct)
    {
        if (!radio)
        {
            await current.EnterLearningAsync(ct).ConfigureAwait(false);
            return;
        }

        var megahertz = learningMegahertz ?? throw new InvalidOperationException(
            "The radio frequency found for this code is no longer known. Cancel and start the action again.");
        await ListenForRadioAsync(current, megahertz, ct).ConfigureAwait(false);
    }

    private async Task DeleteCodeAsync(BroadlinkDevice current, BroadlinkRawCommand request, CancellationToken ct)
    {
        var name = request.Name!;
        var store = RequireCodeStore();
        if (!codes.ContainsKey(name))
        {
            throw new ArgumentException($"No learned code is named '{name}'.");
        }

        var updated = new SortedDictionary<string, byte[]>(codes, StringComparer.Ordinal);
        updated.Remove(name);
        await store.SaveAsync(updated, ct).ConfigureAwait(false);
        ReplaceCodes(updated);
        await AuditAsync("BroadlinkCodeDeleted", request, ct).ConfigureAwait(false);
        await RefreshAfterCommandAsync(current, ct).ConfigureAwait(false);
    }

    private async Task<bool> WaitWithinAsync(CancellationTokenSource window, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(window.Token, ct);
        await Task.Delay(LearnPollInterval, Time, linked.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        ct.ThrowIfCancellationRequested();
        return !window.IsCancellationRequested;
    }

    private void ReplaceCodes(SortedDictionary<string, byte[]> updated)
    {
        lock (healthGate)
        {
            codes = updated;
        }

        descriptorStale = true;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                if (!await TryPromoteAsync(ct).ConfigureAwait(false))
                {
                    delay = Jitter(FollowerRetryInterval);
                }
                else if (!await StillOwnsLeaseAsync(ct).ConfigureAwait(false))
                {
                    logger.LogWarning("Lost the device connection lease; closing the socket so a peer can take over.");
                    following = true;
                    await DropSessionAsync().ConfigureAwait(false);
                    await ReleaseLeaseAsync().ConfigureAwait(false);
                    delay = Jitter(FollowerRetryInterval);
                }
                else
                {
                    await PollAsync(ct).ConfigureAwait(false);
                    attempt = 0;
                    delay = PollInterval;
                }
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                await OnFaultAsync(ex, ct).ConfigureAwait(false);
                attempt++;
                var backoff = TimeSpan.FromTicks(ReconnectBackoffMin.Ticks << Math.Min(attempt - 1, 16));
                delay = Jitter(backoff < ReconnectBackoffMax ? backoff : ReconnectBackoffMax);
            }

            await PauseAsync(delay, ct).ConfigureAwait(false);
        }

        await DropSessionAsync().ConfigureAwait(false);
        await ReleaseLeaseAsync().ConfigureAwait(false);
    }

    private async Task PauseAsync(TimeSpan delay, CancellationToken ct)
    {
        using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(ct, lease?.Lost ?? CancellationToken.None);
        var signal = wake;
        await Task.WhenAny(Task.Delay(delay, Time, interrupted.Token), signal.Task).ConfigureAwait(false);
        await interrupted.CancelAsync().ConfigureAwait(false);
        if (signal.Task.IsCompleted)
        {
            wake = NewSignal();
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task DropReplacedAsync()
    {
        await DropSessionAsync().ConfigureAwait(false);
        wake.TrySetResult();
    }

    private async Task PollAsync(CancellationToken ct)
    {
        await work.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = device ?? await ConnectAsync(ct).ConfigureAwait(false);
            await FeedWatchdogAsync(ct).ConfigureAwait(false);
            await ReadAndPublishAsync(current, ct).ConfigureAwait(false);
        }
        finally
        {
            work.Release();
        }
    }

    private async Task FeedWatchdogAsync(CancellationToken ct)
    {
        var now = Time.GetUtcNow();
        if (lastHeartbeat is { } last && now - last + PollInterval <= HeartbeatInterval)
        {
            return;
        }

        var watchdog = TransportFactory(config!.EndPoint);
        await using (watchdog.ConfigureAwait(false))
        {
            await watchdog.SendAsync(BroadlinkWire.BuildPing(), ct).ConfigureAwait(false);
        }

        if (lastHeartbeat is not null && session is { } current)
        {
            await current.VerifyDeviceAsync(ct).ConfigureAwait(false);
            online = null;
        }

        lastHeartbeat = now;
    }

    private async Task<BroadlinkDevice> ConnectAsync(CancellationToken ct)
    {
        var endPoint = config!.EndPoint;
        var opened = new BroadlinkSession(() => TransportFactory(endPoint), Time) { Timeout = RequestTimeout };
        session = opened;

        var hello = await opened.HelloAsync(ct).ConfigureAwait(false);
        var model = BroadlinkModels.Find(hello.DeviceType)
            ?? throw new BroadlinkUnsupportedException(
                $"The device at {config.Address} reports the product id 0x{hello.DeviceType:X4}, which this plugin does not know.");
        if (BroadlinkMapper.KindOf(model.Family) is null)
        {
            throw new BroadlinkUnsupportedException(
                $"The device at {config.Address} is a {model.Manufacturer} {model.Model}, which this plugin does not support.");
        }

        await opened.AuthenticateAsync(ct).ConfigureAwait(false);

        if (codeStore is not null && BroadlinkMapper.KindOf(model.Family) == BroadlinkKind.Remote)
        {
            ReplaceCodes(await codeStore.LoadAsync(ct).ConfigureAwait(false));
        }

        codesLoaded = true;

        await AdoptAsync($"broadlink-{hello.MacText}", ct).ConfigureAwait(false);
        friendlyName = string.IsNullOrWhiteSpace(hello.Name) ? $"{model.Manufacturer} {model.Model}" : hello.Name;
        metrics.Clear();
        lastTemperature = null;
        lastHeartbeat = null;
        descriptorStale = true;
        device = new BroadlinkDevice(opened, model.Family);
        LogConnected(logger, model.Model, config.Address, sourceId!);
        return device;
    }

    private async Task AdoptAsync(string found, CancellationToken ct)
    {
        var known = sourceId ?? await LoadKnownSourceIdAsync(ct).ConfigureAwait(false);
        if (known == found)
        {
            sourceId = found;
            return;
        }

        if (known is not null && online != false)
        {
            await host.DeviceEvents.DeviceAvailabilityChangedAsync(known, false, ct).ConfigureAwait(false);
        }

        online = null;
        sourceId = found;
        if (codeStore is null)
        {
            return;
        }

        try
        {
            await codeStore.SaveSourceIdAsync(found, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not store which Broadlink device this instance serves.");
        }
    }

    private async Task<string?> LoadKnownSourceIdAsync(CancellationToken ct)
    {
        if (codeStore is null)
        {
            return null;
        }

        try
        {
            return await codeStore.LoadSourceIdAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read which Broadlink device this instance served before.");
            return null;
        }
    }

    private async Task ReadAndPublishAsync(BroadlinkDevice current, CancellationToken ct)
    {
        var reading = Normalize(current.Family, await current.ReadAsync(ct).ConfigureAwait(false));
        var id = sourceId!;
        var names = GetCodeNames();

        var before = metrics.Count;
        metrics.UnionWith(BroadlinkMapper.ReportedMetrics(current.Family, reading));
        if (metrics.Count != before)
        {
            descriptorStale = true;
        }

        if (descriptorStale)
        {
            await AnnounceAsync(BroadlinkMapper.Describe(current.Family, id, friendlyName, metrics, names), ct).ConfigureAwait(false);
        }

        var now = Time.GetUtcNow();
        var state = BroadlinkMapper.State(current.Family, DeviceIdFor(id), id, friendlyName, reading, metrics, names, now);
        await host.DeviceEvents.DeviceStateChangedAsync(id, state, rawVendorPayload: null, ct).ConfigureAwait(false);

        if (online != true)
        {
            await host.DeviceEvents.DeviceAvailabilityChangedAsync(id, true, ct).ConfigureAwait(false);
            online = true;
        }

        lock (healthGate)
        {
            lastSuccessfulPoll = now;
            problem = null;
        }
    }

    private async Task AnnounceAsync(TypedDiscoveredDevice descriptor, CancellationToken ct)
    {
        descriptorStale = false;
        try
        {
            await host.DeviceEvents.DeviceDiscoveredAsync(descriptor, ct).ConfigureAwait(false);
        }
        catch
        {
            descriptorStale = true;
            throw;
        }
    }

    private async Task RefreshAfterCommandAsync(BroadlinkDevice current, CancellationToken ct)
    {
        try
        {
            await ReadAndPublishAsync(current, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("The command was sent, but reading the device back failed: {Reason} The next poll reports its state.", ex.Message);
            if (ex is BroadlinkReplacedException)
            {
                await DropReplacedAsync().ConfigureAwait(false);
            }
        }
    }

    private BroadlinkReading Normalize(BroadlinkFamily family, BroadlinkReading reading)
    {
        if (BroadlinkMapper.KindOf(family) != BroadlinkKind.Remote || reading.TemperatureCelsius is not { } temperature)
        {
            return reading;
        }

        if (Math.Abs(temperature - TemperatureGlitch) < TemperatureResolution / 2)
        {
            if (lastTemperature is not { } previous)
            {
                return reading with { TemperatureCelsius = null };
            }

            if (Math.Abs(previous - temperature) > TemperatureGlitchTolerance)
            {
                return reading with { TemperatureCelsius = previous };
            }
        }

        lastTemperature = temperature;
        return reading;
    }

    private async Task OnFaultAsync(Exception ex, CancellationToken ct)
    {
        var (status, message) = ex switch
        {
            BroadlinkUnsupportedException => (PluginHealthStatus.NotConfigured, ex.Message),
            BroadlinkDeviceException { IsLocked: true } => (PluginHealthStatus.Degraded, LockedMessage),
            BroadlinkException => (PluginHealthStatus.Degraded, $"The device at {config!.Address} cannot be reached or misbehaves: {ex.Message}"),
            SocketException { SocketErrorCode: SocketError.AccessDenied } => (PluginHealthStatus.Degraded,
                $"The system refuses to send to {config!.Address}. It is probably the broadcast address of a network; enter the address of the device itself."),
            _ => (PluginHealthStatus.Degraded, $"Polling the device failed: {ex.Message}"),
        };

        if (ex is BroadlinkException or BroadlinkUnsupportedException or SocketException or IOException)
        {
            logger.LogWarning("Broadlink device at {Address}: {Message} Retrying with backoff.", config!.Address, message);
        }
        else
        {
            logger.LogError(ex, "Unexpected failure in the Broadlink poll loop; retrying with backoff.");
        }

        lock (healthGate)
        {
            problemStatus = status;
            problem = message;
        }

        await DropSessionAsync().ConfigureAwait(false);
        if (isLeader && online != false)
        {
            await MarkOfflineAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task MarkOfflineAsync(CancellationToken ct)
    {
        try
        {
            sourceId ??= await LoadKnownSourceIdAsync(ct).ConfigureAwait(false);
            if (sourceId is null)
            {
                return;
            }

            online = false;
            await host.DeviceEvents.DeviceAvailabilityChangedAsync(sourceId, false, ct).ConfigureAwait(false);
        }
        catch (Exception publishFailure) when (publishFailure is not OperationCanceledException)
        {
            logger.LogWarning(publishFailure, "Could not mark the Broadlink device offline.");
        }
        catch (OperationCanceledException)
        {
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
                logger.LogWarning(ex, "Acquiring the device connection lease failed; retrying as a follower.");
                lease = null;
            }

            if (lease is null)
            {
                following = true;
                return false;
            }

            sourceId = null;
            codesLoaded = false;
        }

        online = null;
        lock (healthGate)
        {
            problem = null;
            lastSuccessfulPoll = null;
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

        if (lease.Lost.IsCancellationRequested)
        {
            return false;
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

    private async Task DropSessionAsync()
    {
        device = null;
        var current = Interlocked.Exchange(ref session, null);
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
            logger.LogDebug(ex, "Closing the Broadlink socket threw.");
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
            logger.LogWarning(ex, "Releasing the device connection lease threw.");
        }
    }

    private static List<(int Channel, bool On)> ParseSwitches(DeviceCommand command)
    {
        var switches = new List<(int Channel, bool On)>();
        foreach (var value in command.Values)
        {
            var isSocket = CanonicalPropertyKey.TryParse(value.Key, out var path, out var channel, out _)
                && string.Equals($"{path}.channels", BroadlinkKeys.OutletChannels, StringComparison.Ordinal);
            if (!isSocket || value.BoolValue is not { } on)
            {
                throw new NotSupportedException($"A Broadlink device cannot be commanded with '{value.Key}'.");
            }

            switches.Add((channel, on));
        }

        return switches.Count > 0
            ? switches
            : throw new ArgumentException("The command names no socket to switch.", nameof(command));
    }

    private static void EnsureSocketsExist(BroadlinkFamily family, List<(int Channel, bool On)> switches)
    {
        var count = BroadlinkMapper.ChannelCount(family);
        if (count == 0)
        {
            throw new NotSupportedException("This Broadlink device has no sockets to switch.");
        }

        foreach (var (channel, _) in switches)
        {
            if (channel < 1 || channel > count)
            {
                throw new NotSupportedException($"This Broadlink device has no socket {channel}; it has {count}.");
            }
        }
    }

    private void RequireConfigured()
    {
        if (config is null)
        {
            throw new InvalidOperationException("The plugin is not configured yet: set the device's IP address first.");
        }
    }

    private BroadlinkDevice RequireConnected() =>
        device ?? throw new InvalidOperationException(
            "The Broadlink device is not connected right now, so the command was not sent. Check the plugin's health and try again.");

    private void RequireAddressed(string deviceSourceId)
    {
        if (!string.Equals(deviceSourceId, sourceId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The command is for '{deviceSourceId}', but the device that now answers at {config!.Address} is '{sourceId}', " +
                "so nothing was sent. Correct the IP address of the plugin instance or reserve it on your router.");
        }
    }

    private BroadlinkCodeStore RequireCodeStore() =>
        codeStore ?? throw new InvalidOperationException(
            "Learned codes need the 'storage' permission. Grant it to the Broadlink plugin and try again.");

    private static Guid DeviceIdFor(string sourceId) => new(MD5.HashData(Encoding.UTF8.GetBytes(sourceId)));

    private static TimeSpan Jitter(TimeSpan interval) =>
        interval + TimeSpan.FromMilliseconds(RandomNumberGenerator.GetInt32(0, (int)(interval.TotalMilliseconds / 2) + 1));

    [LoggerMessage(Level = LogLevel.Information, Message = "Broadlink plugin instance {InstanceId} is not configured yet: {Problem}")]
    private static partial void LogNotConfigured(ILogger logger, Guid instanceId, string? problem);

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to the Broadlink {Model} at {Address} as {SourceId}.")]
    private static partial void LogConnected(ILogger logger, string model, IPAddress address, string sourceId);
}

internal sealed class BroadlinkUnsupportedException(string message) : Exception(message);
