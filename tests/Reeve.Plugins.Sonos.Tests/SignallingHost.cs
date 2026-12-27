using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.Sonos.Tests;

internal sealed class SignallingHost(ILogger? logger = null) : IPluginHostServices, IDeviceEventSink, IDisposable
{
    private readonly FakePluginHostServices fake = logger is null ? new() : new(logger);
    private readonly Signal published = new();

    public RecordingDeviceEventSink DeviceEventSink => fake.DeviceEventSink;
    public IDeviceEventSink DeviceEvents => this;
    public IPluginAuditSink AuditSink => ((IPluginHostServices)fake).AuditSink;
    public IMemoryCache Cache => fake.Cache;
    public ILogger Logger => fake.Logger;
    public IPluginIssueRegistry IssueRegistry => ((IPluginHostServices)fake).IssueRegistry;
    public IPluginDataProtector DataProtector => fake.DataProtector;
    public string ReplicaId => fake.ReplicaId;
    public IReadOnlyCollection<string> GrantedPermissions => fake.GrantedPermissions;
    public PluginDeviceTypeScope GrantedDeviceTypes => fake.GrantedDeviceTypes;
    public T? TryGet<T>() where T : class => fake.TryGet<T>();

    public SignallingHost With<T>(T capability) where T : class
    {
        fake.With(capability);
        return this;
    }

    public Task WhenAsync(Func<RecordingDeviceEventSink, bool> condition) => published.WhenAsync(() => condition(DeviceEventSink));

    public Task WhenPublishedAsync(params string[] uids) =>
        WhenAsync(sink => uids.All(uid => sink.CanonicalStateChanges.Any(c => c.DeviceSourceId == uid)));

    public Task DeviceDiscoveredAsync(TypedDiscoveredDevice device, CancellationToken cancellationToken) =>
        RecordAsync(DeviceEventSink.DeviceDiscoveredAsync(device, cancellationToken));

    public Task DeviceRemovedAsync(string deviceSourceId, CancellationToken cancellationToken) =>
        RecordAsync(DeviceEventSink.DeviceRemovedAsync(deviceSourceId, cancellationToken));

    public Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, CancellationToken cancellationToken) =>
        RecordAsync(DeviceEventSink.DeviceStateChangedAsync(deviceSourceId, stateJson, cancellationToken));

    public Task DeviceStateChangedAsync(
        string deviceSourceId, CanonicalDevice state, string? rawVendorPayload, CancellationToken cancellationToken) =>
        RecordAsync(DeviceEventSink.DeviceStateChangedAsync(deviceSourceId, state, rawVendorPayload, cancellationToken));

    public Task DeviceCapabilitiesChangedAsync(
        string deviceSourceId, CapabilityAvailabilityDescriptor descriptor, CancellationToken cancellationToken) =>
        RecordAsync(DeviceEventSink.DeviceCapabilitiesChangedAsync(deviceSourceId, descriptor, cancellationToken));

    public Task DeviceAvailabilityChangedAsync(string deviceSourceId, bool online, CancellationToken cancellationToken) =>
        RecordAsync(DeviceEventSink.DeviceAvailabilityChangedAsync(deviceSourceId, online, cancellationToken));

    public void Dispose() => fake.Dispose();

    private async Task RecordAsync(Task recorded)
    {
        await recorded;
        published.Raise();
    }
}
