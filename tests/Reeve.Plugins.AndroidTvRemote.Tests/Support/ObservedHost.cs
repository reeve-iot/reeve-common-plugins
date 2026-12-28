using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.AndroidTvRemote.Tests.Support;

internal sealed class Signal
{
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Raise() =>
        Interlocked.Exchange(ref changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    public async Task UntilAsync(Func<bool> holds, string what)
    {
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var next = Volatile.Read(ref changed).Task;
            if (holds()) return;
            try
            {
                await next.WaitAsync(patience.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Never observed: {what}.");
            }
        }
    }
}

internal sealed class ObservedHost : IPluginHostServices, IDisposable
{
    private readonly FakePluginHostServices inner = new();
    private readonly CollectingLogger logger = new();

    public ObservedHost() => DeviceEvents = new SignallingSink(inner.DeviceEventSink, Signal, this);

    public Exception? NextStateFailure { get; set; }

    public Signal Signal { get; } = new();

    public RecordingDeviceEventSink Recorded => inner.DeviceEventSink;

    public InMemoryIssueRegistry Issues => inner.InMemoryIssueRegistry;

    public IReadOnlyList<string> LogLines => logger.Lines;

    public MediaPlayerDevice? State => Recorded.CanonicalStateChanges.LastOrDefault()?.State as MediaPlayerDevice;

    public bool? Online => Recorded.AvailabilityChanges.LastOrDefault()?.Online;

    public ObservedHost With<T>(T implementation) where T : class
    {
        inner.With(implementation);
        return this;
    }

    public async Task<MediaPlayerDevice> StateAsync(Func<MediaPlayerDevice, bool> holds, string what)
    {
        MediaPlayerDevice? seen = null;
        await Signal.UntilAsync(() => (seen = State) is not null && holds(seen), what);
        return seen!;
    }

    public Task OnlineAsync(bool online) => Signal.UntilAsync(() => Online == online, online ? "the TV online" : "the TV offline");

    public T? TryGet<T>() where T : class => inner.TryGet<T>();

    public IDeviceEventSink DeviceEvents { get; }

    public IPluginAuditSink AuditSink => inner.AuditSink;

    public IMemoryCache Cache => inner.Cache;

    public ILogger Logger => logger;

    public IPluginIssueRegistry IssueRegistry => inner.IssueRegistry;

    public IPluginDataProtector DataProtector => inner.DataProtector;

    public string ReplicaId => inner.ReplicaId;

    public IReadOnlyCollection<string> GrantedPermissions => inner.GrantedPermissions;

    public PluginDeviceTypeScope GrantedDeviceTypes => inner.GrantedDeviceTypes;

    public void Dispose() => inner.Dispose();

    private sealed class SignallingSink(RecordingDeviceEventSink recorded, Signal signal, ObservedHost host) : IDeviceEventSink
    {
        public Task DeviceDiscoveredAsync(TypedDiscoveredDevice device, CancellationToken cancellationToken) =>
            ThenRaise(recorded.DeviceDiscoveredAsync(device, cancellationToken));

        public Task DeviceRemovedAsync(string deviceSourceId, CancellationToken cancellationToken) =>
            ThenRaise(recorded.DeviceRemovedAsync(deviceSourceId, cancellationToken));

        public Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, CancellationToken cancellationToken) =>
            ThenRaise(recorded.DeviceStateChangedAsync(deviceSourceId, stateJson, cancellationToken));

        public Task DeviceStateChangedAsync(
            string deviceSourceId, CanonicalDevice state, string? rawVendorPayload, CancellationToken cancellationToken)
        {
            if (host.NextStateFailure is not { } failure)
                return ThenRaise(recorded.DeviceStateChangedAsync(deviceSourceId, state, rawVendorPayload, cancellationToken));
            host.NextStateFailure = null;
            return Task.FromException(failure);
        }

        public Task DeviceCapabilitiesChangedAsync(
            string deviceSourceId, CapabilityAvailabilityDescriptor descriptor, CancellationToken cancellationToken) =>
            ThenRaise(recorded.DeviceCapabilitiesChangedAsync(deviceSourceId, descriptor, cancellationToken));

        public Task DeviceAvailabilityChangedAsync(string deviceSourceId, bool online, CancellationToken cancellationToken) =>
            ThenRaise(recorded.DeviceAvailabilityChangedAsync(deviceSourceId, online, cancellationToken));

        private async Task ThenRaise(Task recording)
        {
            await recording;
            signal.Raise();
        }
    }

    private sealed class CollectingLogger : ILogger
    {
        private readonly List<string> lines = [];

        public IReadOnlyList<string> Lines
        {
            get { lock (lines) return [.. lines]; }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (lines) lines.Add($"{formatter(state, exception)} {exception}");
        }
    }
}
