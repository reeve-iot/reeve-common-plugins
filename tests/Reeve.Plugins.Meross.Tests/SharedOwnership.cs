using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions.Cluster;

namespace Reeve.Plugins.Meross.Tests;

internal sealed class SharedOwnership
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, Lease> holders = [];
    private int acquireAttempts;
    private int releaseCount;

    public int AcquireAttempts => Volatile.Read(ref acquireAttempts);

    public int ReleaseCount => Volatile.Read(ref releaseCount);

    public IPluginConnectionOwnership ForReplica() => new Replica(this);

    public bool FailReleases { get; set; }

    public Func<string, DeviceCommand, CancellationToken, Task>? Holder { get; set; }

    public void TakeOver(string resourceId)
    {
        lock (gate)
        {
            holders[resourceId] = new Lease(this, resourceId);
        }
    }

    public void Release(string resourceId)
    {
        lock (gate)
        {
            holders.Remove(resourceId);
        }
    }

    private sealed class Replica(SharedOwnership owner) : IPluginConnectionOwnership
    {
        public bool IsMultiReplica => true;

        public Task SendDeviceCommandToHolderAsync(
            string resourceId, string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken = default) =>
            owner.Holder is { } holder
                ? holder(deviceSourceId, command, cancellationToken)
                : throw new PluginHolderUnavailableException(resourceId, PluginHolderUnavailableReason.NoHolder);

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref owner.acquireAttempts);
            lock (owner.gate)
            {
                if (owner.holders.ContainsKey(resourceId))
                {
                    return Task.FromResult<IPluginConnectionLease?>(null);
                }

                var lease = new Lease(owner, resourceId);
                owner.holders[resourceId] = lease;
                return Task.FromResult<IPluginConnectionLease?>(lease);
            }
        }
    }

    private sealed class Lease(SharedOwnership owner, string resourceId) : IPluginConnectionLease
    {
        private bool released;

        public string ResourceId => resourceId;

        public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default)
        {
            lock (owner.gate)
            {
                return Task.FromResult(!released && ReferenceEquals(owner.holders.GetValueOrDefault(resourceId), this));
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (owner.gate)
            {
                if (!released)
                {
                    released = true;
                    if (ReferenceEquals(owner.holders.GetValueOrDefault(resourceId), this))
                    {
                        owner.holders.Remove(resourceId);
                        owner.releaseCount++;
                    }
                }
            }

            return owner.FailReleases
                ? ValueTask.FromException(new IOException("The lease store is unreachable."))
                : ValueTask.CompletedTask;
        }
    }
}
