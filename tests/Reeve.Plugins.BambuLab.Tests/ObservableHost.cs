using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.BambuLab.Tests;

internal sealed class ObservableHost(FakePluginHostServices inner) : IPluginHostServices
{
    private readonly FaultableSink sink = new(inner.DeviceEventSink);

    public RecordingLogger Log { get; } = new();

    public RecordingDeviceEventSink Recorded => inner.DeviceEventSink;

    public bool FailStatePublishing
    {
        get => sink.Fail;
        set => sink.Fail = value;
    }

    public int FailedPublishes => sink.Failed;

    public ILogger Logger => Log;

    public IDeviceEventSink DeviceEvents => sink;

    public IPluginAuditSink AuditSink => inner.AuditSink;

    public IMemoryCache Cache => inner.Cache;

    public IPluginDataProtector DataProtector => inner.DataProtector;

    public PluginDeviceTypeScope GrantedDeviceTypes => inner.GrantedDeviceTypes;

    public IReadOnlyCollection<string> GrantedPermissions => inner.GrantedPermissions;

    public IPluginIssueRegistry IssueRegistry => inner.IssueRegistry;

    public string ReplicaId => inner.ReplicaId;

    public T? TryGet<T>()
        where T : class => inner.TryGet<T>();

    private sealed class FaultableSink(RecordingDeviceEventSink recorded) : IDeviceEventSink
    {
        private volatile bool fail;
        private int failed;

        public bool Fail { get => fail; set => fail = value; }

        public int Failed => Volatile.Read(ref failed);

        public Task DeviceDiscoveredAsync(TypedDiscoveredDevice device, CancellationToken cancellationToken) =>
            recorded.DeviceDiscoveredAsync(device, cancellationToken);

        public Task DeviceRemovedAsync(string sourceId, CancellationToken cancellationToken) =>
            recorded.DeviceRemovedAsync(sourceId, cancellationToken);

        public Task DeviceAvailabilityChangedAsync(string sourceId, bool online, CancellationToken cancellationToken) =>
            recorded.DeviceAvailabilityChangedAsync(sourceId, online, cancellationToken);

        public Task DeviceStateChangedAsync(string sourceId, string stateJson, CancellationToken cancellationToken) =>
            Failing() ?? recorded.DeviceStateChangedAsync(sourceId, stateJson, cancellationToken);

        public Task DeviceStateChangedAsync(
            string sourceId, CanonicalDevice state, string? rawVendorPayload, CancellationToken cancellationToken) =>
            Failing() ?? recorded.DeviceStateChangedAsync(sourceId, state, rawVendorPayload, cancellationToken);

        private Task? Failing()
        {
            if (!fail)
            {
                return null;
            }

            Interlocked.Increment(ref failed);
            return Task.FromException(new InvalidOperationException("ingest is down"));
        }
    }
}

internal sealed class RecordingLogger : ILogger
{
    private readonly Lock gate = new();
    private readonly List<(LogLevel Level, string Message)> entries = [];

    public IReadOnlyList<(LogLevel Level, string Message)> Entries
    {
        get
        {
            lock (gate)
            {
                return entries.ToArray();
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (gate)
        {
            entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
