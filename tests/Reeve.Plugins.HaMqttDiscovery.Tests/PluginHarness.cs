using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Shared.Mqtt;
using Reeve.Plugins.HaMqttDiscovery;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

internal sealed class PluginHarness
{
    private readonly List<(string SourceId, CanonicalDevice State)> states = [];
    private readonly List<TypedDiscoveredDevice> discovered = [];
    private readonly List<MqttOutboundMessage> published = [];
    private readonly List<(string SourceId, bool Online)> availability = [];
    private readonly List<(string SourceId, string? Raw)> rawStates = [];
    private readonly List<string> removed = [];
    private readonly WarningRecorder logger = new();
    private readonly TaskCompletionSource discoverySubscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public MqttConnectionOptions? Options { get; private set; }

    public IMqttConnection Connection { get; private set; } = null!;

    public IReadOnlyList<string> Warnings => logger.Warnings;

    public IReadOnlyList<string> Errors => logger.Errors;

    public IReadOnlyList<(LogLevel Level, string Message)> Messages => logger.Messages;

    public IReadOnlyList<(string SourceId, string? Raw)> RawStates { get { lock (rawStates) return rawStates.ToArray(); } }

    public IReadOnlyList<string> Removed { get { lock (removed) return removed.ToArray(); } }

    public IReadOnlyList<(string SourceId, bool Online)> Availability { get { lock (availability) return availability.ToArray(); } }

    public HaMqttDiscoveryPlugin Plugin { get; private set; } = null!;

    public IReadOnlyList<TypedDiscoveredDevice> Discovered { get { lock (discovered) return discovered.ToArray(); } }

    public IReadOnlyList<MqttOutboundMessage> Published { get { lock (published) return published.ToArray(); } }

    public CanonicalDevice LatestState(string sourceId)
    {
        lock (states) return states.Last(s => s.SourceId == sourceId).State;
    }

    public static async Task<PluginHarness> StartAsync(Dictionary<string, string>? config = null, IMqttConnection? connection = null)
    {
        var harness = Create(config, connection: connection);
        await LoneReplica.StartAsync(harness.Plugin);
        if (connection is null) await harness.discoverySubscribed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        return harness;
    }

    public static PluginHarness Create(
        Dictionary<string, string>? config = null,
        IPluginConnectionOwnership? ownership = null,
        TimeSpan? ownershipInterval = null,
        IMqttConnection? connection = null)
    {
        var harness = new PluginHarness();
        var sink = Substitute.For<IDeviceEventSink>();
        sink.When(s => s.DeviceStateChangedAsync(Arg.Any<string>(), Arg.Any<CanonicalDevice>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()))
            .Do(call =>
            {
                lock (harness.states) harness.states.Add(((string)call[0], (CanonicalDevice)call[1]));
                lock (harness.rawStates) harness.rawStates.Add(((string)call[0], (string?)call[2]));
            });
        sink.When(s => s.DeviceRemovedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => { lock (harness.removed) harness.removed.Add((string)call[0]); });
        sink.When(s => s.DeviceAvailabilityChangedAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()))
            .Do(call => { lock (harness.availability) harness.availability.Add(((string)call[0], (bool)call[1])); });
        sink.When(s => s.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()))
            .Do(call => { lock (harness.discovered) harness.discovered.Add((TypedDiscoveredDevice)call[0]); });

        connection ??= harness.RecordingConnection();
        harness.Connection = connection;
        var egress = Substitute.For<IMqttBroker>();
        egress.Open(Arg.Any<MqttConnectionOptions>()).Returns(call =>
        {
            harness.Options = call.Arg<MqttConnectionOptions>();
            return connection;
        });

        var host = LoneReplica.Host(sink, ownership: ownership, mqtt: egress);
        host.Logger.Returns(harness.logger);
        harness.Plugin = ownershipInterval is { } interval
            ? new HaMqttDiscoveryPlugin(Guid.NewGuid(), config ?? LoneReplica.Config(), host) { OwnershipInterval = interval }
            : new HaMqttDiscoveryPlugin(Guid.NewGuid(), config ?? LoneReplica.Config(), host);
        return harness;
    }

    private IMqttConnection RecordingConnection()
    {
        var connection = Substitute.For<IMqttConnection>();
        connection.IsConnected.Returns(true);
        connection.When(c => c.SubscribeAsync(Arg.Is<MqttSubscription>(s => s.TopicFilter.EndsWith("/+/+/+/config")), Arg.Any<CancellationToken>()))
            .Do(_ => discoverySubscribed.TrySetResult());
        connection.When(c => c.PublishAsync(Arg.Any<MqttOutboundMessage>(), Arg.Any<CancellationToken>()))
            .Do(call => { lock (published) published.Add((MqttOutboundMessage)call[0]); });
        return connection;
    }

    private sealed class WarningRecorder : ILogger
    {
        private readonly List<string> warnings = [];
        private readonly List<string> errors = [];
        private readonly List<(LogLevel Level, string Message)> messages = [];

        public IReadOnlyList<string> Warnings
        {
            get { lock (warnings) return warnings.ToArray(); }
        }

        public IReadOnlyList<(LogLevel Level, string Message)> Messages
        {
            get { lock (messages) return messages.ToArray(); }
        }

        public IReadOnlyList<string> Errors
        {
            get { lock (errors) return errors.ToArray(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (messages) messages.Add((logLevel, formatter(state, exception)));
            if (logLevel == LogLevel.Warning)
                lock (warnings) warnings.Add(formatter(state, exception));
            if (logLevel == LogLevel.Error)
                lock (errors) errors.Add(formatter(state, exception));
        }
    }
}
