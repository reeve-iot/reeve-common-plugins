using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;

namespace Reeve.Plugins.Broadlink.Tests;

internal sealed class SharedOwnership
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, Lease> holders = [];
    private int holderCalls;

    public int HolderCalls => Volatile.Read(ref holderCalls);

    public Replica ForReplica() => new(this);

    public void TakeOverByAnotherHost(string resourceId)
    {
        lock (gate)
        {
            holders[resourceId] = new Lease(this, new Replica(this), resourceId);
        }
    }

    internal sealed class Replica(SharedOwnership owner) : IPluginConnectionOwnership
    {
        public IInputPlugin? Plugin { get; set; }

        public bool IsMultiReplica => true;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
        {
            lock (owner.gate)
            {
                if (owner.holders.ContainsKey(resourceId))
                {
                    return Task.FromResult<IPluginConnectionLease?>(null);
                }

                var lease = new Lease(owner, this, resourceId);
                owner.holders[resourceId] = lease;
                return Task.FromResult<IPluginConnectionLease?>(lease);
            }
        }

        public Task SendDeviceCommandToHolderAsync(
            string resourceId, string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken) =>
            Holder(resourceId).SendDeviceCommandAsync(deviceSourceId, command, cancellationToken);

        public Task SendDeviceCommandToHolderAsync(
            string resourceId, string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
            Holder(resourceId).SendDeviceCommandAsync(deviceSourceId, commandName, payloadJson, cancellationToken);

        private IInputPlugin Holder(string resourceId)
        {
            lock (owner.gate)
            {
                if (!owner.holders.TryGetValue(resourceId, out var lease) || lease.Replica.Plugin is null)
                {
                    throw new PluginHolderUnavailableException(resourceId, PluginHolderUnavailableReason.NoHolder);
                }

                Interlocked.Increment(ref owner.holderCalls);
                return lease.Replica.Plugin;
            }
        }
    }

    private sealed class Lease(SharedOwnership owner, Replica replica, string resourceId) : IPluginConnectionLease
    {
        public Replica Replica => replica;

        public string ResourceId => resourceId;

        public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default)
        {
            lock (owner.gate)
            {
                return Task.FromResult(ReferenceEquals(owner.holders.GetValueOrDefault(resourceId), this));
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (owner.gate)
            {
                if (ReferenceEquals(owner.holders.GetValueOrDefault(resourceId), this))
                {
                    owner.holders.Remove(resourceId);
                }
            }

            return ValueTask.CompletedTask;
        }
    }
}
