using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;

namespace Reeve.Plugins.Sonos.Tests;

internal sealed class SharedOwnership
{
    private static readonly AsyncLocal<bool> RunningForwardedCall = new();

    private readonly Lock gate = new();
    private readonly Dictionary<string, Lease> holders = [];
    private readonly Signal attempted = new();
    private int holderCalls;

    public int HolderCalls => Volatile.Read(ref holderCalls);

    public Replica ForReplica() => new(this);

    public bool IsHeld(string resourceId)
    {
        lock (gate)
        {
            return holders.ContainsKey(resourceId);
        }
    }

    public void MoveToPeer(string resourceId)
    {
        lock (gate)
        {
            holders[resourceId] = new Lease(this, resourceId, new Replica(this));
        }
    }

    public void Free(string resourceId)
    {
        lock (gate)
        {
            holders.Remove(resourceId);
        }
    }

    internal sealed class Replica(SharedOwnership owner) : IPluginConnectionOwnership
    {
        private int acquireAttempts;
        private int releaseAttempts;

        public IInputPlugin? Plugin { get; set; }

        public int AcquireAttempts => Volatile.Read(ref acquireAttempts);

        public Exception? ReleaseFailure { get; set; }

        public Func<string, Task> BeforeAcquire { get; set; } = _ => Task.CompletedTask;

        public int ReleaseAttempts => Volatile.Read(ref releaseAttempts);

        internal void CountRelease() => Interlocked.Increment(ref releaseAttempts);

        public Task WhenAttemptedAsync(int attempts) => owner.attempted.WhenAsync(() => AcquireAttempts >= attempts);

        public bool IsMultiReplica => true;

        public async Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
        {
            await BeforeAcquire(resourceId);
            Interlocked.Increment(ref acquireAttempts);
            owner.attempted.Raise();
            lock (owner.gate)
            {
                if (owner.holders.ContainsKey(resourceId))
                {
                    return null;
                }

                var lease = new Lease(owner, resourceId, this);
                owner.holders[resourceId] = lease;
                return lease;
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
        private bool released;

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
            holder.CountRelease();
            if (holder.ReleaseFailure is { } failure) return ValueTask.FromException(failure);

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
