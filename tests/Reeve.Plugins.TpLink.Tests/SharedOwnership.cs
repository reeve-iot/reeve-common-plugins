using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;

namespace Reeve.Plugins.TpLink.Tests;

internal sealed class SharedOwnership
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, Lease> holders = [];
    private int holderCalls;

    public int HolderCalls => Volatile.Read(ref holderCalls);

    public bool LosesConfirmations { get; set; }

    public Replica ForReplica() => new(this);

    public void ReleaseByAnotherHost(string resourceId)
    {
        lock (gate)
        {
            holders.Remove(resourceId);
        }
    }

    public void TakeOverByAnotherHost(string resourceId)
    {
        lock (gate)
        {
            var fenced = holders.GetValueOrDefault(resourceId);
            holders[resourceId] = new Lease(this, new Replica(this), resourceId);
            fenced?.Fence();
        }
    }

    public void SignalLoss(string resourceId)
    {
        lock (gate)
        {
            holders.GetValueOrDefault(resourceId)?.Fence();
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
            RelayAsync(resourceId, holder => holder.SendDeviceCommandAsync(deviceSourceId, command, cancellationToken));

        public Task SendDeviceCommandToHolderAsync(
            string resourceId, string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
            RelayAsync(resourceId, holder => holder.SendDeviceCommandAsync(deviceSourceId, commandName, payloadJson, cancellationToken));

        public Task TriggerResyncOnHolderAsync(string resourceId, CancellationToken cancellationToken) =>
            RelayAsync(resourceId, holder => holder.TriggerResyncAsync(cancellationToken));

        private async Task RelayAsync(string resourceId, Func<IInputPlugin, Task> call)
        {
            var holder = Holder(resourceId);
            try
            {
                await call(holder);
            }
            catch (Exception ex)
            {
                throw new PluginHolderCallFailedException(resourceId, ex switch
                {
                    NotSupportedException => "not-supported",
                    ArgumentException => "invalid-argument",
                    TimeoutException => "timeout",
                    _ => "error",
                });
            }

            if (owner.LosesConfirmations)
            {
                throw new PluginHolderCallUnconfirmedException(resourceId);
            }
        }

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
        private readonly CancellationTokenSource lost = new();

        public Replica Replica => replica;

        public CancellationToken Lost => lost.Token;

        public void Fence() => lost.Cancel();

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
