using System.Globalization;
using System.Runtime.Loader;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Plugins.HomeKitController.Canonical;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.HomeKitController;

public sealed partial class HomeKitControllerPlugin : IInputPlugin, IInstanceActionFlowProvider, IInstanceRemovalHandler
{
    private const string NotPairedMessage =
        "Not paired yet. Run the \"Pair accessory\" action with the accessory's setup code.";

    internal const string UnfinishedPairingMessage =
        "The last pairing was not finished: the accessory may already hold it. Run the \"Unpair accessory\" action to withdraw it, then pair again.";

    private const string StorageMissingMessage =
        "The storage permission is not granted, so the pairing keys cannot be kept. Grant it and reload the plugin.";

    private readonly Guid instanceId;
    private readonly IPluginHostServices hostServices;
    private readonly ILogger logger;
    private readonly IPluginConnectionOwnership? ownership;
    private readonly HomeKitConfig? config;
    private readonly string? configError;
    private readonly HomeKitPairingStore? store;
    private readonly IReadOnlyCollection<IInstanceActionFlow> actionFlows;

    private readonly SemaphoreSlim stateLock = new(1, 1);
    private readonly SemaphoreSlim pairingTurn = new(1, 1);
    private readonly CancellationTokenSource instanceRemoval = new();
    private readonly CancellationToken deletionBegun;
    private readonly Dictionary<HapCharacteristicId, HapValue> values = [];
    private readonly HashSet<HapCharacteristicId> unreachable = [];
    private readonly HashSet<string> offline = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> announced = new(StringComparer.Ordinal);
    private IReadOnlyList<HomeKitDevice> devices = [];
    private List<HapCharacteristicId> withoutEvents = [];

    private CancellationTokenSource? lifetimeCts;
    private CancellationTokenSource pairingChanged = new();
    private Task? workerTask;
    private Action<AssemblyLoadContext>? unloadHandler;
    private IPluginConnectionLease? lease;
    private IHapSession? session;
    private volatile bool started;
    private volatile bool isLeader;
    private volatile bool paired;
    private volatile bool pairingRejected;
    private volatile bool pairingKnown;
    private volatile bool pairingStored;
    private volatile bool failing;
    private volatile string? lastError;
    private DateTimeOffset? lastSuccessfulRead;
    private bool reportedUnavailable;
    private int failedAttempts;

    public HomeKitControllerPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
    {
        this.instanceId = instanceId;
        deletionBegun = instanceRemoval.Token;
        this.hostServices = hostServices ?? throw new ArgumentNullException(nameof(hostServices));
        logger = hostServices.Logger;
        ownership = hostServices.TryGet<IPluginConnectionOwnership>();

        try
        {
            this.config = HomeKitConfig.Parse(config, logger);
        }
        catch (ArgumentException ex)
        {
            configError = ex.Message;
        }

        if (hostServices.TryGet<IObjectStorageAccess>()?.Storage is { } storage)
        {
            store = new HomeKitPairingStore(storage, instanceId);
        }

        actionFlows =
        [
            new HomeKitPairActionFlow(this),
            new HomeKitUnpairActionFlow(this),
        ];
    }

    public bool SupportsTypedCommands => true;

    public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows => actionFlows;

    internal HomeKitConfig? Config => config;

    internal string? ConfigError => configError ?? (store is null ? StorageMissingMessage : null);

    internal HomeKitPairingStore? Store => store;

    internal IHapConnector Connector { get; set; } = new HapConnector(TimeSpan.FromSeconds(10));

    internal IHapEndpointResolver EndpointResolver { get; set; } = new MdnsHapEndpointResolver(new ZeroconfHapBrowser());

    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    internal TimeSpan LeaseProbeInterval { get; set; } = TimeSpan.FromSeconds(15);

    internal TimeSpan FollowerRetryInterval { get; set; } = TimeSpan.FromSeconds(15);

    internal TimeSpan UnpairedRetryInterval { get; set; } = TimeSpan.FromSeconds(15);

    internal TimeSpan RejectedRetryInterval { get; set; } = TimeSpan.FromMinutes(2);

    internal TimeSpan? PollIntervalOverride { get; set; }

    internal Func<int, TimeSpan> Backoff { get; set; } = attempt =>
        TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Min(attempt - 1, 6))));

    internal bool IsLeader => isLeader;

    internal bool IsConnected => session is not null;

    internal void NotifyPairingChanged()
    {
        var previous = Interlocked.Exchange(ref pairingChanged, new CancellationTokenSource());
        previous.Cancel();
    }

    public string? DescribeInstanceRemoval() => pairingStored
        ? $"The pairing is also removed from the accessory at {config!.Host}; if it cannot be reached now, it needs a factory reset before it can be paired again."
        : null;

    public async Task OnInstanceRemovingAsync(CancellationToken cancellationToken)
    {
        await instanceRemoval.CancelAsync().ConfigureAwait(false);
        await StopAsync(cancellationToken).ConfigureAwait(false);
        if (config is null || store is null)
        {
            return;
        }

        try
        {
            await pairingTurn.WaitAsync(cancellationToken).ConfigureAwait(false);
            pairingTurn.Release();
            if (await store.LoadAsync(cancellationToken).ConfigureAwait(false) is not { } pairing)
            {
                return;
            }

            await WithdrawStoredAsync(config, store, pairing, cancellationToken).ConfigureAwait(false);
            pairingStored = false;
        }
        catch (Exception ex)
        {
            LogPairingLeft(logger, ex, config.Host);
            throw;
        }
    }

    private async Task WithdrawStoredAsync(
        HomeKitConfig accessory, HomeKitPairingStore pairings, HapPairing pairing, CancellationToken cancellationToken)
    {
        try
        {
            await WithdrawAsync(accessory, pairing, cancellationToken).ConfigureAwait(false);
            await pairings.DeleteAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            if (await pairings.LoadAsync(cancellationToken).ConfigureAwait(false) is not null)
            {
                throw;
            }
        }
    }

    internal async Task<T> PairInTurnAsync<T>(Func<CancellationToken, Task<T>> pair, T refusal, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deletionBegun);
        try
        {
            await pairingTurn.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                var result = await pair(linked.Token).ConfigureAwait(false);
                return deletionBegun.IsCancellationRequested ? refusal : result;
            }
            finally
            {
                pairingTurn.Release();
            }
        }
        catch (OperationCanceledException) when (deletionBegun.IsCancellationRequested)
        {
            return refusal;
        }
    }

    internal async Task WithdrawAsync(HomeKitConfig accessory, HapPairing pairing, CancellationToken cancellationToken)
    {
        var endpoint = await EndpointResolver
            .ResolveAsync(accessory, pairing.AccessoryPairingId is { Length: > 0 } id ? id : null, cancellationToken).ConfigureAwait(false);
        try
        {
            await using var withdrawing = await Connector.ConnectAsync(endpoint, pairing, cancellationToken).ConfigureAwait(false);
            await withdrawing.RemovePairingAsync(pairing.ControllerPairingId, cancellationToken).ConfigureAwait(false);
        }
        catch (HapPairingNotHeldException)
        {
        }
        catch (Exception ex) when (ex is HapRemovalUnconfirmedException or HapPairingException { Error: HapPairingError.Authentication })
        {
            if (!await IsProvenGoneAsync(endpoint, pairing, cancellationToken).ConfigureAwait(false))
            {
                throw;
            }
        }
    }

    private async Task<bool> IsProvenGoneAsync(HapEndpoint endpoint, HapPairing pairing, CancellationToken cancellationToken)
    {
        try
        {
            await using var stillHeld = await Connector.ConnectAsync(endpoint, pairing, cancellationToken).ConfigureAwait(false);
            return false;
        }
        catch (HapPairingNotHeldException)
        {
            return true;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Whether the accessory still holds the pairing could not be checked.");
            return false;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (config is null || store is null)
        {
            LogNotConfigured(logger, instanceId, ConfigError);
            return Task.CompletedTask;
        }

        lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        started = true;

        var context = AssemblyLoadContext.GetLoadContext(typeof(HomeKitControllerPlugin).Assembly);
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
                logger.LogWarning("The HomeKit plugin worker did not finish within the timeout; releasing resources anyway.");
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
        instanceRemoval.Dispose();
    }

    public PluginHealthReport GetHealth()
    {
        var now = Clock.GetUtcNow();
        if (config is null || store is null)
        {
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, ConfigError, now);
        }

        if (!started)
        {
            return new PluginHealthReport(PluginHealthStatus.Unknown, "Not started.", now);
        }

        if (pairingRejected)
        {
            return new PluginHealthReport(PluginHealthStatus.Unhealthy, lastError, now);
        }

        if (failing)
        {
            return new PluginHealthReport(PluginHealthStatus.Degraded, lastError, now);
        }

        if (ownership is not null && !isLeader)
        {
            return new PluginHealthReport(PluginHealthStatus.Healthy, "follower — another replica holds the accessory connection", now);
        }

        if (!pairingKnown)
        {
            return new PluginHealthReport(PluginHealthStatus.Unknown, "Starting.", now);
        }

        if (!paired)
        {
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, lastError ?? NotPairedMessage, now);
        }

        if (session is null || lastSuccessfulRead is not { } read)
        {
            return new PluginHealthReport(PluginHealthStatus.Degraded, lastError ?? "Connecting to the accessory.", now);
        }

        var age = now - read;
        var interval = PollIntervalOverride ?? config.PollInterval;
        return age > interval * 3
            ? new PluginHealthReport(PluginHealthStatus.Degraded, $"Last successful read {age.TotalSeconds:0} s ago. {lastError}", now)
            : new PluginHealthReport(PluginHealthStatus.Healthy, null, now);
    }

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (config is null || store is null || !started)
        {
            return;
        }

        if (ownership is not null && !isLeader)
        {
            await HolderCommand.SendAsync(
                ct => ownership.TriggerResyncOnHolderAsync(config.Host, ct),
                "the accessory connection", "the resync", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (session is { } current)
        {
            await RefreshAsync(current, publishAll: true, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The HomeKit plugin accepts typed canonical commands only.");

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (config is null || store is null)
        {
            throw new InvalidOperationException($"The plugin is not configured: {ConfigError}");
        }

        if (ownership is not null && !isLeader)
        {
            await HolderCommand.SendAsync(
                ct => ownership.SendDeviceCommandToHolderAsync(config.Host, deviceSourceId, command, ct),
                "the accessory connection", "the command", cancellationToken).ConfigureAwait(false);
            return;
        }

        var current = session ?? throw new InvalidOperationException(
            "The accessory connection is not open (starting up, not paired or reconnecting); the command was not sent.");
        var device = devices.FirstOrDefault(candidate => candidate.SourceId == deviceSourceId)
            ?? throw new InvalidOperationException($"The accessory has no device '{deviceSourceId}'; the command was not sent.");

        var writes = device.Translate(command);
        if (writes.Count == 0)
        {
            return;
        }

        try
        {
            await current.WriteAsync(writes, cancellationToken).ConfigureAwait(false);
        }
        catch (HapCharacteristicException)
        {
            await ReadBackAsync(current, device, writes, cancellationToken).ConfigureAwait(false);
            throw;
        }

        await ApplyAsync(writes.ToDictionary(write => write.Id, write => write.Value), publishAll: false, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task ReadBackAsync(
        IHapSession current, HomeKitDevice device, IReadOnlyList<HapWrite> writes, CancellationToken cancellationToken)
    {
        var written = writes.Select(write => write.Id).ToHashSet();
        var readable = device.Watched.Select(characteristic => characteristic.Id).Where(written.Contains).ToList();
        try
        {
            var read = await current.ReadAsync(readable, cancellationToken).ConfigureAwait(false);
            await ApplyAsync(read.Values, publishAll: false, cancellationToken, read.Unreachable).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The state of {Device} could not be read back after a refused command.", device.SourceId);
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!await TryAcquireLeaseAsync(cancellationToken).ConfigureAwait(false))
                {
                    failing = false;
                    pairingRejected = false;
                    await DelayAsync(Jitter(FollowerRetryInterval), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var changed = pairingChanged.Token;
                var pairing = await store!.LoadAsync(cancellationToken).ConfigureAwait(false);
                pairingKnown = true;
                pairingStored = pairing is not null;
                if (pairing is not { IsConfirmed: true })
                {
                    await IdleUnpairedAsync(pairing is null ? null : UnfinishedPairingMessage, changed, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                paired = true;
                await ServeAsync(pairing, cancellationToken).ConfigureAwait(false);
                failedAttempts = 0;
                await ReleaseAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is HapPairingNotHeldException or HapPairingException { Error: HapPairingError.Authentication })
            {
                failing = false;
                pairingRejected = true;
                lastError = $"The accessory at {config!.Host} does not accept the stored pairing. If another accessory has this address now, " +
                    "correct the address. If the accessory was reset or its pairing was removed elsewhere, " +
                    "run the Unpair action, with Forget ticked if it is refused, and pair again.";
                LogPairingRejected(logger, ex, config.Host);
                await FailAsync(RejectedRetryInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                pairingRejected = false;
                failing = true;
                lastError = ex.Message;
                failedAttempts++;
                var delay = Jitter(Backoff(failedAttempts));
                logger.LogWarning(ex, "The accessory connection failed (attempt {Attempt}); retrying in {Delay}.", failedAttempts, delay);
                await FailAsync(delay, cancellationToken).ConfigureAwait(false);
            }
        }

        await TeardownAsync().ConfigureAwait(false);
    }

    private async Task IdleUnpairedAsync(string? problem, CancellationToken pairingChangedToken, CancellationToken cancellationToken)
    {
        paired = false;
        failing = false;
        pairingRejected = false;
        lastError = problem;
        await ForgetDevicesAsync(cancellationToken).ConfigureAwait(false);
        await WaitAsync(UnpairedRetryInterval, pairingChangedToken, cancellationToken).ConfigureAwait(false);
        if (!await StillOwnsLeaseAsync(cancellationToken).ConfigureAwait(false))
        {
            await ReleaseAsync().ConfigureAwait(false);
        }
    }

    private async Task FailAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        await ReportUnavailableAsync().ConfigureAwait(false);
        await ReleaseAsync().ConfigureAwait(false);
        try
        {
            await WaitAsync(delay, pairingChanged.Token, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ServeAsync(HapPairing pairing, CancellationToken cancellationToken)
    {
        var lost = lease?.Lost ?? CancellationToken.None;
        using var tenure = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lost);
        try
        {
            await HoldConnectionAsync(pairing, tenure.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            LogLeaseLost(logger, ex);
        }
    }

    private async Task HoldConnectionAsync(HapPairing pairing, CancellationToken cancellationToken)
    {
        var endpoint = await EndpointResolver.ResolveAsync(config!, pairing.AccessoryPairingId, cancellationToken).ConfigureAwait(false);
        var opened = await Connector.ConnectAsync(endpoint, pairing, cancellationToken).ConfigureAwait(false);
        pairingRejected = false;

        using var serving = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var accessories = await opened.GetAccessoriesAsync(serving.Token).ConfigureAwait(false);
            await AdoptAsync(pairing, accessories, serving.Token).ConfigureAwait(false);
            session = opened;

            var notifying = devices.SelectMany(device => device.Watched).Where(characteristic => characteristic.Notifies)
                .Select(characteristic => characteristic.Id).Distinct().ToList();
            withoutEvents = notifying;
            foreach (var (id, status) in await SubscribeAsync(opened, serving.Token).ConfigureAwait(false))
            {
                LogSubscriptionRefused(logger, id, HapStatus.Describe(status));
            }

            await RefreshAsync(opened, publishAll: true, serving.Token).ConfigureAwait(false);
            LogConnected(logger, endpoint.Host, endpoint.Port, devices.Count);

            Task[] loops =
            [
                PumpEventsAsync(opened, serving.Token),
                PollLoopAsync(opened, serving.Token),
                WatchLeaseAsync(serving.Token),
                WatchPairingAsync(pairing, serving.Token),
            ];
            var first = await Task.WhenAny(loops).ConfigureAwait(false);
            await serving.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(loops).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            cancellationToken.ThrowIfCancellationRequested();
            if (first.IsFaulted)
            {
                await first.ConfigureAwait(false);
            }
        }
        finally
        {
            session = null;
            await opened.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task WatchPairingAsync(HapPairing pairing, CancellationToken cancellationToken)
    {
        while (true)
        {
            var changed = pairingChanged.Token;
            await WaitAsync(UnpairedRetryInterval, changed, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!await IsStillStoredAsync(pairing, cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    private async Task<bool> IsStillStoredAsync(HapPairing pairing, CancellationToken cancellationToken)
    {
        try
        {
            var stored = await store!.LoadAsync(cancellationToken).ConfigureAwait(false);
            return stored is not null
                && stored.ControllerPairingId == pairing.ControllerPairingId
                && stored.AccessoryPairingId == pairing.AccessoryPairingId;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The stored pairing could not be read; keeping the open accessory connection.");
            return true;
        }
    }

    private async Task WatchLeaseAsync(CancellationToken cancellationToken)
    {
        do
        {
            await Task.Delay(LeaseProbeInterval, cancellationToken).ConfigureAwait(false);
        }
        while (await StillOwnsLeaseAsync(cancellationToken).ConfigureAwait(false));

        LogLeaseLost(logger, null);
    }

    private async Task PumpEventsAsync(IHapSession current, CancellationToken cancellationToken)
    {
        await foreach (var changes in current.Events.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            await ApplyAsync(changes, publishAll: false, cancellationToken).ConfigureAwait(false);
        }

        throw new HapProtocolException("The accessory closed the connection.");
    }

    private async Task PollLoopAsync(IHapSession current, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(PollIntervalOverride ?? config!.PollInterval, cancellationToken).ConfigureAwait(false);
            await RefreshAsync(current, publishAll: false, cancellationToken).ConfigureAwait(false);
            await SubscribeAsync(current, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyDictionary<HapCharacteristicId, int>> SubscribeAsync(IHapSession current, CancellationToken cancellationToken)
    {
        if (withoutEvents.Count == 0)
        {
            return new Dictionary<HapCharacteristicId, int>();
        }

        var refused = await current.SubscribeAsync(withoutEvents, cancellationToken).ConfigureAwait(false);
        withoutEvents = [.. refused.Keys];
        return refused;
    }

    private async Task RefreshAsync(IHapSession current, bool publishAll, CancellationToken cancellationToken)
    {
        var ids = devices.SelectMany(device => device.Watched).Select(characteristic => characteristic.Id).Distinct().ToList();
        var read = await current.ReadAsync(ids, cancellationToken).ConfigureAwait(false);
        lastSuccessfulRead = Clock.GetUtcNow();
        lastError = null;
        failing = false;
        failedAttempts = 0;
        await ApplyAsync(read.Values, publishAll, cancellationToken, read.Unreachable).ConfigureAwait(false);
    }

    private async Task AdoptAsync(HapPairing pairing, IReadOnlyList<HapAccessory> accessories, CancellationToken cancellationToken)
    {
        await stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var mapped = HomeKitDeviceMapper.Map(pairing.AccessoryPairingId, accessories);
            values.Clear();
            unreachable.Clear();
            offline.Clear();
            foreach (var characteristic in accessories.SelectMany(accessory => accessory.Services).SelectMany(service => service.Characteristics))
            {
                if (characteristic.Readable && characteristic.InitialValue.Kind != HapValueKind.Null)
                {
                    values[characteristic.Id] = characteristic.InitialValue;
                }
            }

            var snapshot = new HapValues(values);
            foreach (var gone in announced.Keys.Where(sourceId => mapped.All(device => device.SourceId != sourceId)).ToList())
            {
                await hostServices.DeviceEvents.DeviceRemovedAsync(gone, cancellationToken).ConfigureAwait(false);
                announced.Remove(gone);
            }

            foreach (var device in mapped)
            {
                var fingerprint = Fingerprint(device);
                if (!announced.TryGetValue(device.SourceId, out var known) || known != fingerprint)
                {
                    await hostServices.DeviceEvents.DeviceDiscoveredAsync(device.Describe(snapshot), cancellationToken).ConfigureAwait(false);
                    announced[device.SourceId] = fingerprint;
                }
            }

            devices = mapped;
        }
        finally
        {
            stateLock.Release();
        }
    }

    private static string Fingerprint(HomeKitDevice device) =>
        device.Name + "|" + string.Join(';', device.Watched.Select(characteristic =>
            string.Create(CultureInfo.InvariantCulture,
                $"{characteristic.Id}:{characteristic.Type}:{characteristic.Writable}:{characteristic.MinValue}:{characteristic.MaxValue}:{characteristic.MinStep}:{(characteristic.ValidValues is null ? "" : string.Join(',', characteristic.ValidValues))}")));

    private async Task ApplyAsync(
        IReadOnlyDictionary<HapCharacteristicId, HapValue> changes, bool publishAll, CancellationToken cancellationToken,
        IReadOnlySet<HapCharacteristicId>? unanswered = null)
    {
        await stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var changedIds = Remember(changes);
            unreachable.ExceptWith(changes.Keys);
            unreachable.UnionWith(unanswered ?? new HashSet<HapCharacteristicId>());

            var snapshot = new HapValues(values);
            var observedAt = Clock.GetUtcNow();
            foreach (var device in devices)
            {
                await PublishAsync(device, snapshot, observedAt, publishAll, changedIds, cancellationToken).ConfigureAwait(false);
            }

            if (publishAll)
            {
                reportedUnavailable = false;
            }
        }
        finally
        {
            stateLock.Release();
        }
    }

    private HashSet<HapCharacteristicId> Remember(IReadOnlyDictionary<HapCharacteristicId, HapValue> changes)
    {
        var changedIds = new HashSet<HapCharacteristicId>();
        foreach (var (id, value) in changes)
        {
            if (!values.TryGetValue(id, out var known) || known != value)
            {
                values[id] = value;
                changedIds.Add(id);
            }
        }

        return changedIds;
    }

    private async Task PublishAsync(
        HomeKitDevice device, HapValues snapshot, DateTimeOffset observedAt, bool publishAll,
        HashSet<HapCharacteristicId> changedIds, CancellationToken cancellationToken)
    {
        if (device.Watched.Any(characteristic => unreachable.Contains(characteristic.Id)))
        {
            if (offline.Add(device.SourceId))
            {
                await hostServices.DeviceEvents.DeviceAvailabilityChangedAsync(device.SourceId, false, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        var returned = offline.Remove(device.SourceId);
        if ((publishAll || returned || device.Watched.Any(characteristic => changedIds.Contains(characteristic.Id)))
            && device.BuildState(snapshot, online: true, observedAt) is { } state)
        {
            await hostServices.DeviceEvents.DeviceStateChangedAsync(device.SourceId, state, rawVendorPayload: null, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task ForgetDevicesAsync(CancellationToken cancellationToken)
    {
        await stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var sourceId in announced.Keys.ToList())
            {
                await hostServices.DeviceEvents.DeviceRemovedAsync(sourceId, cancellationToken).ConfigureAwait(false);
                announced.Remove(sourceId);
            }

            devices = [];
            values.Clear();
            unreachable.Clear();
            offline.Clear();
        }
        finally
        {
            stateLock.Release();
        }
    }

    private async Task ReportUnavailableAsync()
    {
        if (!isLeader || reportedUnavailable)
        {
            return;
        }

        try
        {
            foreach (var device in devices)
            {
                await hostServices.DeviceEvents.DeviceAvailabilityChangedAsync(device.SourceId, false, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            reportedUnavailable = true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not report the accessory's devices unavailable.");
        }
    }

    private async Task<bool> TryAcquireLeaseAsync(CancellationToken cancellationToken)
    {
        if (isLeader)
        {
            return true;
        }

        if (ownership is null)
        {
            isLeader = true;
            return true;
        }

        lease = await ownership.TryAcquireAsync(config!.Host, cancellationToken).ConfigureAwait(false);
        isLeader = lease is not null;
        return isLeader;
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

    private async Task ReleaseAsync()
    {
        var current = Interlocked.Exchange(ref session, null);
        if (current is not null)
        {
            await current.DisposeAsync().ConfigureAwait(false);
        }

        var currentLease = Interlocked.Exchange(ref lease, null);
        if (currentLease is not null)
        {
            try
            {
                await currentLease.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Releasing the connection lease failed.");
            }
        }

        isLeader = false;
    }

    private async Task TeardownAsync()
    {
        var context = AssemblyLoadContext.GetLoadContext(typeof(HomeKitControllerPlugin).Assembly);
        if (context is not null && unloadHandler is not null)
        {
            context.Unloading -= unloadHandler;
            unloadHandler = null;
        }

        await ReleaseAsync().ConfigureAwait(false);
    }

    private static async Task WaitAsync(TimeSpan delay, CancellationToken wake, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(wake, cancellationToken);
        try
        {
            await Task.Delay(delay, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }

    private static TimeSpan Jitter(TimeSpan interval) =>
        interval + TimeSpan.FromMilliseconds(
            System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, ((int)interval.TotalMilliseconds / 2) + 1));

    private static Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        delay <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(delay, cancellationToken);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pairing of this deleted instance could not be removed from the accessory at {Host}. If the accessory still holds it, it needs a factory reset before it can be paired again.")]
    private static partial void LogPairingLeft(ILogger logger, Exception exception, string host);

    [LoggerMessage(Level = LogLevel.Information, Message = "HomeKit plugin instance {InstanceId} is not configured: {Problem}")]
    private static partial void LogNotConfigured(ILogger logger, Guid instanceId, string? problem);

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to the HomeKit accessory at {Host}:{Port} with {Devices} devices.")]
    private static partial void LogConnected(ILogger logger, string host, int port, int devices);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Lost the connection lease; the accessory connection is closed so a peer can take over.")]
    private static partial void LogLeaseLost(ILogger logger, Exception? exception);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The accessory refused to send events for characteristic {Characteristic}: {Reason}. Its value comes from the poll until it accepts.")]
    private static partial void LogSubscriptionRefused(ILogger logger, HapCharacteristicId characteristic, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "The HomeKit accessory at {Host} rejected the stored pairing.")]
    private static partial void LogPairingRejected(ILogger logger, Exception exception, string host);
}
