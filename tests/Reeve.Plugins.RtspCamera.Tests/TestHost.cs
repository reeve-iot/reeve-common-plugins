using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.RtspCamera.Tests;

internal sealed class RecordingEventSink(RecordingDeviceEventSink inner) : IDeviceEventSink
{
    private readonly List<DeviceEventOccurredEvent> _events = new();
    private int _refusals;

    public int RefuseNextDiscoveries
    {
        set => Volatile.Write(ref _refusals, value);
    }

    public IReadOnlyList<DeviceEventOccurredEvent> Events
    {
        get { lock (_events) { return _events.ToArray(); } }
    }

    public Task DeviceDiscoveredAsync(TypedDiscoveredDevice device, CancellationToken ct = default)
        => Interlocked.Decrement(ref _refusals) >= 0
            ? Task.FromException(new InvalidOperationException("The host refused the declaration."))
            : inner.DeviceDiscoveredAsync(device, ct);

    public Task DeviceRemovedAsync(string deviceSourceId, CancellationToken ct = default)
        => inner.DeviceRemovedAsync(deviceSourceId, ct);

    public Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, CancellationToken ct = default)
        => inner.DeviceStateChangedAsync(deviceSourceId, stateJson, ct);

    public Task DeviceStateChangedAsync(
        string deviceSourceId, CanonicalDevice state, string? rawVendorPayload, CancellationToken ct = default)
        => inner.DeviceStateChangedAsync(deviceSourceId, state, rawVendorPayload, ct);

    public Task DeviceAvailabilityChangedAsync(string deviceSourceId, bool online, CancellationToken ct = default)
        => inner.DeviceAvailabilityChangedAsync(deviceSourceId, online, ct);

    public Task DeviceEventOccurredAsync(
        string deviceSourceId, DeviceEventOccurredEvent occurred, string? rawPayload = null,
        DateTimeOffset? observedAtUtc = null, CancellationToken ct = default)
    {
        lock (_events) { _events.Add(occurred); }
        return Task.CompletedTask;
    }
}

internal sealed class TestHost : IPluginHostServices
{
    private readonly FakePluginHostServices _inner = new();

    public TestHost() => Events = new RecordingEventSink(_inner.DeviceEventSink);

    public RecordingEventSink Events { get; }

    public RecordingDeviceEventSink DeviceEventSink => _inner.DeviceEventSink;

    public TestHost With<T>(T implementation) where T : class
    {
        _inner.With(implementation);
        return this;
    }

    public T? TryGet<T>() where T : class => _inner.TryGet<T>();

    public bool Has<T>() where T : class => ((IPluginHostServices)_inner).Has<T>();

    public IPluginAuditSink AuditSink => _inner.AuditSink;

    public IDeviceEventSink DeviceEvents => Events;

    public IMemoryCache Cache => _inner.Cache;

    public ILogger Logger => _inner.Logger;

    public IPluginIssueRegistry IssueRegistry => _inner.IssueRegistry;

    public IPluginDataProtector DataProtector => _inner.DataProtector;

    public string ReplicaId => _inner.ReplicaId;

    public IReadOnlyCollection<string> GrantedPermissions => _inner.GrantedPermissions;

    public PluginDeviceTypeScope GrantedDeviceTypes => _inner.GrantedDeviceTypes;
}
