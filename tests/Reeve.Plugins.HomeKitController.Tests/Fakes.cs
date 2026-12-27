using System.Threading.Channels;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController.Tests;

internal sealed class Signal
{
    private readonly object gate = new();
    private TaskCompletionSource next = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int count;

    public int Count => Volatile.Read(ref count);

    public void Raise()
    {
        TaskCompletionSource previous;
        lock (gate)
        {
            count++;
            previous = next;
            next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        previous.TrySetResult();
    }

    public async Task UntilAsync(Func<bool> condition, string what)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            Task waiting;
            lock (gate)
            {
                waiting = next.Task;
            }

            if (condition())
            {
                return;
            }

            try
            {
                await waiting.WaitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"{what} did not happen within 10 s.");
            }
        }
    }

    public Task CountAsync(int expected, string what) => UntilAsync(() => Count >= expected, what);
}

internal sealed class FakeSession(IReadOnlyList<HapAccessory> accessories) : IHapSession
{
    private readonly Channel<IReadOnlyDictionary<HapCharacteristicId, HapValue>> events =
        Channel.CreateUnbounded<IReadOnlyDictionary<HapCharacteristicId, HapValue>>();

    public Dictionary<HapCharacteristicId, HapValue> Values { get; } = accessories
        .SelectMany(accessory => accessory.Services).SelectMany(service => service.Characteristics)
        .Where(characteristic => characteristic.InitialValue.Kind != HapValueKind.Null)
        .ToDictionary(characteristic => characteristic.Id, characteristic => characteristic.InitialValue);

    public List<HapWrite> Writes { get; } = [];

    public List<HapCharacteristicId> Subscribed { get; } = [];

    public List<string> RemovedPairings { get; } = [];

    public Signal Reads { get; } = new();

    public Signal Disposed { get; } = new();

    public Exception? WriteFailure { get; set; }

    public Dictionary<HapCharacteristicId, HapValue> AcceptedDespiteFailure { get; } = [];

    public HashSet<HapCharacteristicId> RefusedEvents { get; } = [];

    public Signal Subscriptions { get; } = new();

    public HashSet<HapCharacteristicId> Unreachable { get; } = [];

    public ChannelReader<IReadOnlyDictionary<HapCharacteristicId, HapValue>> Events => events.Reader;

    public Task<IReadOnlyList<HapAccessory>> GetAccessoriesAsync(CancellationToken cancellationToken) => Task.FromResult(accessories);

    public Task<HapReading> ReadAsync(
        IReadOnlyCollection<HapCharacteristicId> ids, CancellationToken cancellationToken)
    {
        lock (Unreachable)
        {
            var values = ids.Where(id => Values.ContainsKey(id) && !Unreachable.Contains(id)).ToDictionary(id => id, id => Values[id]);
            var unanswered = ids.Where(Unreachable.Contains).ToHashSet();
            Reads.Raise();
            return Task.FromResult(new HapReading(values, unanswered));
        }
    }

    public Task WriteAsync(IReadOnlyCollection<HapWrite> writes, CancellationToken cancellationToken)
    {
        if (WriteFailure is not null)
        {
            foreach (var (id, value) in AcceptedDespiteFailure)
            {
                Values[id] = value;
            }

            throw WriteFailure;
        }

        Writes.AddRange(writes);
        foreach (var write in writes)
        {
            Values[write.Id] = write.Value;
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<HapCharacteristicId, int>> SubscribeAsync(
        IReadOnlyCollection<HapCharacteristicId> ids, CancellationToken cancellationToken)
    {
        lock (Unreachable)
        {
            Subscribed.AddRange(ids.Where(id => !RefusedEvents.Contains(id)));
            IReadOnlyDictionary<HapCharacteristicId, int> refused = ids.Where(RefusedEvents.Contains).ToDictionary(id => id, _ => -70402);
            Subscriptions.Raise();
            return Task.FromResult(refused);
        }
    }

    public Task RemovePairingAsync(string controllerPairingId, CancellationToken cancellationToken)
    {
        RemovedPairings.Add(controllerPairingId);
        return Task.CompletedTask;
    }

    public void Push(HapCharacteristicId id, HapValue value)
    {
        Values[id] = value;
        events.Writer.TryWrite(new Dictionary<HapCharacteristicId, HapValue> { [id] = value });
    }

    public void SetUnreachable(HapCharacteristicId id, bool isUnreachable)
    {
        lock (Unreachable)
        {
            _ = isUnreachable ? Unreachable.Add(id) : Unreachable.Remove(id);
        }
    }

    public void Break(Exception? reason = null) => events.Writer.TryComplete(reason);

    public ValueTask DisposeAsync()
    {
        Break();
        Disposed.Raise();
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeConnector : IHapConnector
{
    public static readonly HapPairing Pairing = new(Hap.PairingId, [1, 2, 3], "controller-1", [4, 5, 6], [7, 8, 9]);

    public Queue<Func<IHapSession>> Sessions { get; } = new();

    public Func<IHapSession>? Always { get; set; }

    public Exception? PairFailure { get; set; }

    public Action? Paired { get; set; }

    public Func<Task>? Starting { get; set; }

    public Exception? StartFailure { get; set; }

    public List<string> SetupCodes { get; } = [];

    public Signal Connects { get; } = new();

    public async Task<HapPairing> PairAsync(
        HapEndpoint endpoint, string setupCode, string controllerPairingId, Func<HapPairing, Task> keepUnconfirmed, CancellationToken cancellationToken)
    {
        SetupCodes.Add(setupCode);
        await (Starting?.Invoke() ?? Task.CompletedTask);
        if (StartFailure is not null)
        {
            throw StartFailure;
        }

        await keepUnconfirmed(HapPairing.Unconfirmed(endpoint.AnnouncedId, controllerPairingId, Pairing.ControllerPrivateKey, Pairing.ControllerPublicKey));
        Paired?.Invoke();
        return PairFailure is null ? Pairing : throw PairFailure;
    }

    public Task<IHapSession> ConnectAsync(HapEndpoint endpoint, HapPairing pairing, CancellationToken cancellationToken)
    {
        try
        {
            var factory = Sessions.Count > 0 ? Sessions.Dequeue() : Always ?? throw new HapProtocolException("No accessory answers.");
            return Task.FromResult(factory());
        }
        catch (Exception ex)
        {
            return Task.FromException<IHapSession>(ex);
        }
        finally
        {
            Connects.Raise();
        }
    }
}

internal sealed class HeardOnTheNetwork(params HapAdvertisement[] advertisements) : IHapBrowser
{
    public int Scans { get; private set; }

    public Task<IReadOnlyList<HapAdvertisement>> BrowseAsync(CancellationToken cancellationToken)
    {
        Scans++;
        return Task.FromResult<IReadOnlyList<HapAdvertisement>>(advertisements);
    }
}

internal sealed class FakeResolver : IHapEndpointResolver
{
    public Task<HapEndpoint> ResolveAsync(HomeKitConfig config, string? accessoryPairingId, CancellationToken cancellationToken) =>
        Task.FromResult(new HapEndpoint(Address ?? config.Host, Port ?? config.Port ?? 51826));

    public int? Port { get; init; }

    public string? Address { get; init; }
}

internal sealed class FakeClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class FakeOwnership : IPluginConnectionOwnership
{
    private readonly CancellationTokenSource lost = new();

    public void Fence()
    {
        Grant = false;
        lost.Cancel();
    }

    public bool Grant { get; set; } = true;

    public bool Owned { get; set; } = true;

    public Signal Attempts { get; } = new();

    public Signal Released { get; } = new();

    public Signal Probes { get; } = new();

    public List<(string Resource, string Device, DeviceCommand Command)> Forwarded { get; } = [];

    public bool IsMultiReplica => true;

    public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
    {
        IPluginConnectionLease? lease = Grant ? new Lease(this, resourceId) : null;
        Attempts.Raise();
        return Task.FromResult(lease);
    }

    public Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        Forwarded.Add((resourceId, deviceSourceId, command));
        return Task.CompletedTask;
    }

    private sealed class Lease(FakeOwnership owner, string resourceId) : IPluginConnectionLease
    {
        public string ResourceId { get; } = resourceId;

        public CancellationToken Lost => owner.lost.Token;

        public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default)
        {
            owner.Probes.Raise();
            return Task.FromResult(owner.Owned);
        }

        public ValueTask DisposeAsync()
        {
            owner.Released.Raise();
            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class RecordingLogger : ILogger
{
    private readonly List<string> lines = [];

    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (lines)
            {
                return [.. lines];
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (lines)
        {
            lines.Add($"{logLevel} {formatter(state, exception)} {exception}");
        }
    }
}

internal sealed class TestHost : IPluginHostServices, IDeviceEventSink, IObjectStorageAccess, IDisposable
{
    private readonly RecordingLogger log = new();
    private readonly FakePluginHostServices inner;
    private readonly bool grantStorage;

    public TestHost(bool grantStorage = true, FakeOwnership? ownership = null)
    {
        inner = new FakePluginHostServices(log);
        Storage = inner.InMemoryObjectStorage;
        this.grantStorage = grantStorage;
        Ownership = ownership;
    }

    public FakeOwnership? Ownership { get; }

    public Signal Changed { get; } = new();

    public RecordingDeviceEventSink Sink => inner.DeviceEventSink;

    public RecordingAuditWriter Audit => inner.AuditWriter;

    public FakePluginHostServices.FakeObjectStorage Objects => inner.InMemoryObjectStorage;

    public IObjectStorage Storage { get; set; }

    public IReadOnlyList<string> LogLines => log.Lines;

    public IPluginAuditSink AuditSink => inner.AuditSink;

    public IDeviceEventSink DeviceEvents => this;

    public IMemoryCache Cache => inner.Cache;

    public ILogger Logger => inner.Logger;

    public IPluginIssueRegistry IssueRegistry => inner.IssueRegistry;

    public IPluginDataProtector DataProtector => inner.DataProtector;

    public string ReplicaId => inner.ReplicaId;

    public IReadOnlyCollection<string> GrantedPermissions => grantStorage ? [PluginPermissions.Storage] : [];

    public PluginDeviceTypeScope GrantedDeviceTypes => inner.GrantedDeviceTypes;

    public T? TryGet<T>() where T : class
    {
        if (typeof(T) == typeof(IObjectStorageAccess))
        {
            return grantStorage ? this as T : null;
        }

        return typeof(T) == typeof(IPluginConnectionOwnership) ? Ownership as T : inner.TryGet<T>();
    }

    public IEnumerable<T> States<T>() where T : CanonicalDevice =>
        Sink.CanonicalStateChanges.Select(change => change.State).OfType<T>();

    public async Task DeviceDiscoveredAsync(TypedDiscoveredDevice device, CancellationToken cancellationToken)
    {
        await Sink.DeviceDiscoveredAsync(device, cancellationToken);
        Changed.Raise();
    }

    public async Task DeviceRemovedAsync(string deviceSourceId, CancellationToken cancellationToken)
    {
        await Sink.DeviceRemovedAsync(deviceSourceId, cancellationToken);
        Changed.Raise();
    }

    public async Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, CancellationToken cancellationToken)
    {
        await Sink.DeviceStateChangedAsync(deviceSourceId, stateJson, cancellationToken);
        Changed.Raise();
    }

    public async Task DeviceStateChangedAsync(string deviceSourceId, CanonicalDevice state, string? rawVendorPayload, CancellationToken cancellationToken)
    {
        await Sink.DeviceStateChangedAsync(deviceSourceId, state, rawVendorPayload, cancellationToken);
        Changed.Raise();
    }

    public async Task DeviceAvailabilityChangedAsync(string deviceSourceId, bool online, CancellationToken cancellationToken)
    {
        await Sink.DeviceAvailabilityChangedAsync(deviceSourceId, online, cancellationToken);
        Changed.Raise();
    }

    public Task DeviceEventOccurredAsync(string deviceSourceId, DeviceEventOccurredEvent @event, string? rawPayload = null,
        DateTimeOffset? observedAtUtc = null, CancellationToken cancellationToken = default) =>
        Sink.DeviceEventOccurredAsync(deviceSourceId, @event, rawPayload, observedAtUtc, cancellationToken);

    public void Dispose() => inner.Dispose();
}
