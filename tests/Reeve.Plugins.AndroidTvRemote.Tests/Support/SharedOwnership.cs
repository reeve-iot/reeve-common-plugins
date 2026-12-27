using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;

namespace Reeve.Plugins.AndroidTvRemote.Tests.Support;

internal sealed class SharedOwnership
{
    private static readonly AsyncLocal<bool> RunningForwardedCall = new();

    private readonly Lock gate = new();
    private readonly Dictionary<string, Lease> holders = [];
    private int holderCalls;

    public int HolderCalls => Volatile.Read(ref holderCalls);

    public Exception? CarrierFailure { get; set; }

    public Exception? HolderFailure { get; set; }

    public Exception? AcquireFailure { get; set; }

    public Replica ForReplica() => new(this);

    public bool IsHeld(string resourceId)
    {
        lock (gate)
        {
            return holders.ContainsKey(resourceId);
        }
    }

    public void Take(string resourceId)
    {
        lock (gate)
        {
            holders.Remove(resourceId);
        }
    }

    public void Fence(string resourceId)
    {
        Lease? lost;
        lock (gate)
        {
            holders.Remove(resourceId, out lost);
        }

        lost?.Fence();
    }

    internal sealed class Replica(SharedOwnership owner) : IPluginConnectionOwnership
    {
        private int acquireAttempts;

        public IInputPlugin? Plugin { get; set; }

        public int AcquireAttempts => Volatile.Read(ref acquireAttempts);

        public bool IsMultiReplica => true;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref acquireAttempts);
            if (owner.AcquireFailure is { } failure)
            {
                owner.AcquireFailure = null;
                throw failure;
            }

            lock (owner.gate)
            {
                if (owner.holders.ContainsKey(resourceId))
                {
                    return Task.FromResult<IPluginConnectionLease?>(null);
                }

                var lease = new Lease(owner, resourceId, this);
                owner.holders[resourceId] = lease;
                return Task.FromResult<IPluginConnectionLease?>(lease);
            }
        }

        public Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, DeviceCommand command,
            CancellationToken cancellationToken) =>
            ForwardAsync(resourceId, plugin => plugin.SendDeviceCommandAsync(deviceSourceId, command, cancellationToken),
                cancellationToken);

        public Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, string commandName,
            string payloadJson, CancellationToken cancellationToken) =>
            ForwardAsync(resourceId,
                plugin => plugin.SendDeviceCommandAsync(deviceSourceId, commandName, payloadJson, cancellationToken),
                cancellationToken);

        public Task TriggerResyncOnHolderAsync(string resourceId, CancellationToken cancellationToken) =>
            ForwardAsync(resourceId, plugin => plugin.TriggerResyncAsync(cancellationToken), cancellationToken);

        private async Task ForwardAsync(string resourceId, Func<IInputPlugin, Task> call, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref owner.holderCalls);

            if (RunningForwardedCall.Value)
            {
                throw new PluginHolderUnavailableException(resourceId, PluginHolderUnavailableReason.AlreadyForwarded);
            }

            Replica holder;
            lock (owner.gate)
            {
                holder = owner.holders.GetValueOrDefault(resourceId)?.Holder
                    ?? throw new PluginHolderUnavailableException(resourceId, PluginHolderUnavailableReason.NoHolder);
            }

            if (ReferenceEquals(holder, this))
            {
                await RunForwardedAsync(Plugin!, call);
                return;
            }

            if (owner.CarrierFailure is { } failure)
            {
                throw failure;
            }

            if (owner.HolderFailure is { } holderFailure)
            {
                throw new PluginHolderCallFailedException(resourceId, ReasonOf(holderFailure));
            }

            var plugin = holder.Plugin
                ?? throw new PluginHolderUnavailableException(resourceId, PluginHolderUnavailableReason.HolderMoved);

            try
            {
                await RunForwardedAsync(plugin, call);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new PluginHolderCallFailedException(resourceId, ReasonOf(ex));
            }
        }

        private static string ReasonOf(Exception exception) => exception switch
        {
            PluginHolderUnavailableException => "forwarded-again",
            NotSupportedException => "not-supported",
            ArgumentException => "invalid-argument",
            TimeoutException or OperationCanceledException { InnerException: TimeoutException } => "timeout",
            _ => "error",
        };

        private static async Task RunForwardedAsync(IInputPlugin plugin, Func<IInputPlugin, Task> call)
        {
            RunningForwardedCall.Value = true;
            await call(plugin);
        }
    }

    private sealed class Lease(SharedOwnership owner, string resourceId, Replica holder) : IPluginConnectionLease
    {
        private readonly CancellationTokenSource lost = new();
        private bool released;

        public CancellationToken Lost => lost.Token;

        public void Fence() => lost.Cancel();

        public string ResourceId => resourceId;

        public Replica Holder => holder;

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
                    }
                }
            }

            return ValueTask.CompletedTask;
        }
    }
}
