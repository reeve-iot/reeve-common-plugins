using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.Onvif.Tests;

internal sealed class Signal
{
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Raise() =>
        Interlocked.Exchange(ref _changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .TrySetResult();

    public async Task UntilAsync(Func<bool> holds, string what)
    {
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            var changed = Volatile.Read(ref _changed).Task;
            if (holds())
            {
                return;
            }

            try
            {
                await changed.WaitAsync(patience.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Never observed: {what}.");
            }
        }
    }
}

internal sealed class SignallingSink(RecordingDeviceEventSink inner, Signal signal) : IDeviceEventSink
{
    public bool RefusesDevices { get; set; }

    public bool RefusesEvents { get; set; }

    public async Task DeviceDiscoveredAsync(TypedDiscoveredDevice device, CancellationToken ct = default)
    {
        if (RefusesDevices)
        {
            throw new InvalidOperationException("The host refused the device.");
        }

        await inner.DeviceDiscoveredAsync(device, ct);
        signal.Raise();
    }

    public async Task DeviceRemovedAsync(string deviceSourceId, CancellationToken ct = default)
    {
        await inner.DeviceRemovedAsync(deviceSourceId, ct);
        signal.Raise();
    }

    public Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, CancellationToken ct = default)
        => inner.DeviceStateChangedAsync(deviceSourceId, stateJson, ct);

    public async Task DeviceStateChangedAsync(
        string deviceSourceId, CanonicalDevice state, string? rawVendorPayload, CancellationToken ct = default)
    {
        await inner.DeviceStateChangedAsync(deviceSourceId, state, rawVendorPayload, ct);
        signal.Raise();
    }

    public async Task DeviceAvailabilityChangedAsync(string deviceSourceId, bool online, CancellationToken ct = default)
    {
        await inner.DeviceAvailabilityChangedAsync(deviceSourceId, online, ct);
        signal.Raise();
    }

    public async Task DeviceEventOccurredAsync(
        string deviceSourceId, DeviceEventOccurredEvent occurred, string? rawPayload = null,
        DateTimeOffset? observedAtUtc = null, CancellationToken ct = default)
    {
        if (RefusesEvents)
        {
            throw new InvalidOperationException("The host refused the event.");
        }

        await inner.DeviceEventOccurredAsync(deviceSourceId, occurred, rawPayload, observedAtUtc, ct);
        signal.Raise();
    }
}

internal sealed class SignallingLogger(ILogger inner, Signal signal) : ILogger
{
    public List<string> Lines { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        inner.Log(logLevel, eventId, state, exception, formatter);
        lock (Lines) { Lines.Add($"{formatter(state, exception)} {exception}"); }
        signal.Raise();
    }
}

internal sealed class LoopbackEgress : IHttpEgress
{
    public TimeSpan? Timeout { get; set; }

    public PluginHttpClientOptions? Requested { get; private set; }

    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null)
    {
        Requested = options;
        return new HttpClient { Timeout = Timeout ?? options?.Timeout ?? TimeSpan.FromSeconds(100) };
    }
}

internal sealed class FakeOwnership : IPluginConnectionOwnership
{
    private readonly List<FakeLease> _leases = [];

    public bool Grant { get; set; } = true;

    public event Action? Attempted;

    public int Attempts { get; private set; }

    public int Probes { get; private set; }

    public List<(string ResourceId, string DeviceSourceId, DeviceCommand Command)> Forwarded { get; } = [];

    public List<string> Resyncs { get; } = [];

    public Exception? ForwardFailure { get; set; }

    public bool IsMultiReplica => true;

    public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
    {
        Attempts++;
        Attempted?.Invoke();
        if (!Grant)
        {
            return Task.FromResult<IPluginConnectionLease?>(null);
        }

        var lease = new FakeLease(resourceId, () =>
        {
            Probes++;
            Attempted?.Invoke();
        });
        lock (_leases) { _leases.Add(lease); }
        return Task.FromResult<IPluginConnectionLease?>(lease);
    }

    public Task SendDeviceCommandToHolderAsync(
        string resourceId, string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        if (ForwardFailure is not null)
        {
            return Task.FromException(ForwardFailure);
        }

        Forwarded.Add((resourceId, deviceSourceId, command));
        return Task.CompletedTask;
    }

    public Task TriggerResyncOnHolderAsync(string resourceId, CancellationToken cancellationToken)
    {
        Resyncs.Add(resourceId);
        return Task.CompletedTask;
    }

    public void Revoke()
    {
        Grant = false;
        lock (_leases) { _leases.ForEach(lease => lease.Owned = false); }
    }

    public int Released
    {
        get { lock (_leases) { return _leases.Count(lease => lease.Disposed); } }
    }

    private sealed class FakeLease(string resourceId, Action probed) : IPluginConnectionLease
    {
        public string ResourceId => resourceId;

        public bool Owned { get; set; } = true;

        public bool Disposed { get; private set; }

        public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default)
        {
            probed();
            return Task.FromResult(Owned);
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class TestHost : IPluginHostServices
{
    private readonly FakePluginHostServices _inner = new();

    public TestHost(bool grantHttp = true)
    {
        Events = new SignallingSink(_inner.DeviceEventSink, Signal);
        Logger = new SignallingLogger(_inner.Logger, Signal);
        if (grantHttp)
        {
            _inner.With<IHttpEgress>(Egress);
        }
    }

    public Signal Signal { get; } = new();

    public TestHost WithStorage(IObjectStorage storage) => With<IObjectStorageAccess>(new StorageAccess(storage));

    public static IObjectStorage NewStorage() => new FakePluginHostServices().InMemoryObjectStorage;

    private sealed class StorageAccess(IObjectStorage storage) : IObjectStorageAccess
    {
        public IObjectStorage Storage => storage;
    }

    public LoopbackEgress Egress { get; } = new();

    public SignallingSink Events { get; }

    public RecordingDeviceEventSink Recorded => _inner.DeviceEventSink;

    public TestHost With<T>(T implementation) where T : class
    {
        _inner.With(implementation);
        return this;
    }

    public T? TryGet<T>() where T : class => _inner.TryGet<T>();

    public IPluginAuditSink AuditSink => _inner.AuditSink;

    public IDeviceEventSink DeviceEvents => Events;

    public IMemoryCache Cache => _inner.Cache;

    public ILogger Logger { get; }

    public IReadOnlyList<string> LogLines
    {
        get
        {
            var lines = ((SignallingLogger)Logger).Lines;
            lock (lines) { return [.. lines]; }
        }
    }

    public IPluginIssueRegistry IssueRegistry => _inner.IssueRegistry;

    public IPluginDataProtector DataProtector => _inner.DataProtector;

    public string ReplicaId => _inner.ReplicaId;

    public IReadOnlyCollection<string> GrantedPermissions => _inner.GrantedPermissions;

    public PluginDeviceTypeScope GrantedDeviceTypes => _inner.GrantedDeviceTypes;
}
