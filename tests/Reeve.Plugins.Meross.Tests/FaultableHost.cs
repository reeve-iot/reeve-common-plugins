using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.Meross.Tests;

internal sealed class FaultableHost(FakePluginHostServices inner) : IPluginHostServices
{
    public FaultableEvents Events { get; } = new(inner.DeviceEventSink);

    public ILogger Logger => inner.Logger;

    public IDeviceEventSink DeviceEvents => Events;

    public IPluginAuditSink AuditSink => inner.AuditSink;

    public IMemoryCache Cache => inner.Cache;

    public IPluginDataProtector DataProtector => inner.DataProtector;

    public PluginDeviceTypeScope GrantedDeviceTypes => inner.GrantedDeviceTypes;

    public IReadOnlyCollection<string> GrantedPermissions => inner.GrantedPermissions;

    public IPluginIssueRegistry IssueRegistry => inner.IssueRegistry;

    public string ReplicaId => inner.ReplicaId;

    public T? TryGet<T>()
        where T : class => inner.TryGet<T>();
}

internal sealed class FaultableEvents(RecordingDeviceEventSink recorded) : IDeviceEventSink
{
    public bool FailAnnouncements { get; set; }

    public Task DeviceDiscoveredAsync(TypedDiscoveredDevice device, CancellationToken cancellationToken) =>
        FailAnnouncements
            ? Task.FromException(new InvalidOperationException("The device store is down."))
            : recorded.DeviceDiscoveredAsync(device, cancellationToken);

    public Task DeviceRemovedAsync(string sourceId, CancellationToken cancellationToken) =>
        recorded.DeviceRemovedAsync(sourceId, cancellationToken);

    public Task DeviceAvailabilityChangedAsync(string sourceId, bool online, CancellationToken cancellationToken) =>
        recorded.DeviceAvailabilityChangedAsync(sourceId, online, cancellationToken);

    public Task DeviceStateChangedAsync(string sourceId, string stateJson, CancellationToken cancellationToken) =>
        recorded.DeviceStateChangedAsync(sourceId, stateJson, cancellationToken);

    public Task DeviceStateChangedAsync(
        string sourceId, CanonicalDevice state, string? rawVendorPayload, CancellationToken cancellationToken) =>
        recorded.DeviceStateChangedAsync(sourceId, state, rawVendorPayload, cancellationToken);
}
