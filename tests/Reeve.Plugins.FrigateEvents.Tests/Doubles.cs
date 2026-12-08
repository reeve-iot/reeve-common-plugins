using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Shared.Mqtt;
using Reeve.Plugins.FrigateEvents.Frigate.Tests;

namespace Reeve.Plugins.FrigateEvents.Tests;

internal sealed class FakeEvents(bool accepts = true) : IDeviceEventContribution
{
    public bool Accepts { get; set; } = accepts;
    public bool ThrowOnce { get; set; }

    public int ThrowOnCall { get; set; }

    public Exception Failure { get; set; } = new InvalidOperationException("host failed");
    private int _calls;
    private readonly List<(Guid DeviceId, DeviceEventOccurredEvent Event, DateTimeOffset? ObservedAtUtc)> _reported =
        new();

    public IReadOnlyList<(Guid DeviceId, DeviceEventOccurredEvent Event, DateTimeOffset? ObservedAtUtc)> Reported
    {
        get { lock (_reported) { return _reported.ToArray(); } }
    }

    public int Count(string eventType)
    {
        lock (_reported)
        {
            return _reported.Count(r => string.Equals(r.Event.EventType, eventType, StringComparison.Ordinal));
        }
    }

    public Task<bool> ContributeEventAsync(
        Guid deviceId, DeviceEventOccurredEvent @event, DateTimeOffset? observedAtUtc, CancellationToken ct)
    {
        if (ThrowOnCall != 0 && Interlocked.Increment(ref _calls) == ThrowOnCall)
        {
            return Task.FromException<bool>(Failure);
        }

        if (ThrowOnce)
        {
            ThrowOnce = false;
            return Task.FromException<bool>(new InvalidOperationException("host refused"));
        }

        if (!Accepts)
        {
            return Task.FromResult(false);
        }

        lock (_reported)
        {
            _reported.Add((deviceId, @event, observedAtUtc));
        }

        return Task.FromResult(true);
    }
}

internal sealed class FakeSwitchOwnership : IPluginConnectionOwnership
{
    public bool IsMultiReplica => true;
    public bool PeerHolds { get; set; }
    public bool LeaseLost { get; set; }

    public TaskCompletionSource? AcquireBarrier { get; set; }

    public TaskCompletionSource? ProbeBarrier { get; set; }
    private int _held;

    public int HeldLeases => Volatile.Read(ref _held);

    public async Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken ct = default)
    {
        if (AcquireBarrier is { } barrier) await barrier.Task.ConfigureAwait(false);
        if (PeerHolds || LeaseLost) return null;
        Interlocked.Increment(ref _held);
        return new FakeLease(this, resourceId);
    }

    private sealed class FakeLease(FakeSwitchOwnership owner, string resourceId) : IPluginConnectionLease
    {
        private int _disposed;
        public string ResourceId { get; } = resourceId;
        public async Task<bool> IsStillOwnedAsync(CancellationToken ct = default)
        {
            if (owner.ProbeBarrier is { } barrier) await barrier.Task.ConfigureAwait(false);
            return !owner.LeaseLost;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Interlocked.Decrement(ref owner._held);
            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class FakeDevices : IDeviceReadAccess
{
    private readonly DeviceDetail? _device;

    private FakeDevices(DeviceDetail? device) => _device = device;

    public static FakeDevices Empty() => new(null);

    public static FakeDevices WithCamera(
        string sourceId = "camera-11111111-2222-3333-4444-555555555555",
        string pluginTypeId = "rtsp-camera",
        string deviceType = "Camera")
    {
        var id = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
        return new FakeDevices(new DeviceDetail
        {
            Id = id,
            SourceId = sourceId,
            FriendlyName = "Terrace",
            DeviceType = deviceType,
            Availability = "Online",
            RoomId = null,
            RoomName = null,
            CategoryId = null,
            CategoryKey = null,
            CategoryName = null,
            CapturedAtUtc = null,
            LastSeenAtUtc = null,
            Freshness = "fresh",
            State = null,
            IsControllable = false,
            Capabilities = Array.Empty<DeviceCapability>(),
            EffectiveAccess = new EffectiveDeviceAccess
            {
                DeviceId = id,
                CanView = true,
                CanControl = true,
                ResolutionSource = "test",
                OverrideMode = null,
                IsTimeRestricted = false,
                IsWithinAllowedWindow = true
            },
            UnmappedProperties = Array.Empty<DeviceUnmappedProperty>(),
            RecentCommands = Array.Empty<DeviceCommandLogEntry>(),
            AvailabilityDescriptor = null,
            CanonicalState = null,
            PluginTypeId = pluginTypeId,
            PluginDisplayName = null,
            LocationSubject = null,
            FreshnessTtlSecondsOverride = null,
            FreshnessTtlSecondsEffective = null,
            RetiredAtUtc = null,
            ReplacedByDeviceId = null,
            ReplacedByFriendlyName = null,
            ReplacementRemoved = false,
            ExcludeFromAverageTemperature = false
        });
    }

    public Task<DeviceDetail?> GetDeviceAsync(Guid deviceId, CancellationToken ct)
        => Task.FromResult(_device);

    public Task<IReadOnlyCollection<DeviceSummary>> GetVisibleDevicesAsync(CancellationToken ct)
        => throw new NotSupportedException();

    public Task<IReadOnlyCollection<DeviceSummary>> GetVisibleDevicesForUserAsync(Guid userId, CancellationToken ct)
        => throw new NotSupportedException();

    public Task<IReadOnlyCollection<DeviceDetail>> GetVisibleDevicesForUserAsync(
        Guid userId, IReadOnlyCollection<Guid> deviceIds, CancellationToken ct)
        => throw new NotSupportedException();

    public IDeviceStateFeed StateFeed => throw new NotSupportedException();

    public ITypedDeviceStateFeed TypedStateFeed => throw new NotSupportedException();

    public IPluginDeviceMetadata DeviceMetadata => throw new NotSupportedException();
}

internal sealed class FakeMqttAccess : IMqttBroker
{
    public FakeMqttConnection Connection { get; } = new();

    public List<MqttConnectionOptions> Requested { get; } = [];

    public IMqttConnection Open(MqttConnectionOptions options)
    {
        Requested.Add(options);
        return Connection;
    }
}

internal sealed class FakeOwnership(bool heldByPeer) : IPluginConnectionOwnership
{
    public bool IsMultiReplica => true;

    public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken ct = default)
        => Task.FromResult<IPluginConnectionLease?>(heldByPeer ? null : new Lease(resourceId));

    private sealed class Lease(string resourceId) : IPluginConnectionLease
    {
        public string ResourceId { get; } = resourceId;
        public Task<bool> IsStillOwnedAsync(CancellationToken ct = default) => Task.FromResult(true);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
