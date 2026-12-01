using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;
using Reeve.Plugins.HaMqttDiscovery;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

internal sealed class PluginHarness
{
    private readonly List<(string SourceId, CanonicalDevice State)> states = [];
    private readonly List<TypedDiscoveredDevice> discovered = [];
    private readonly List<MqttOutboundMessage> published = [];
    private readonly List<(string SourceId, bool Online)> availability = [];
    private readonly WarningRecorder logger = new();

    public MqttConnectionOptions? Options { get; private set; }

    public IMqttConnection Connection { get; private set; } = null!;

    public IReadOnlyList<string> Warnings => logger.Warnings;

    public IReadOnlyList<(string SourceId, bool Online)> Availability { get { lock (availability) return availability.ToArray(); } }

    public HaMqttDiscoveryPlugin Plugin { get; private set; } = null!;

    public IReadOnlyList<TypedDiscoveredDevice> Discovered { get { lock (discovered) return discovered.ToArray(); } }

    public IReadOnlyList<MqttOutboundMessage> Published { get { lock (published) return published.ToArray(); } }

    public CanonicalDevice LatestState(string sourceId)
    {
        lock (states) return states.Last(s => s.SourceId == sourceId).State;
    }

    public static async Task<PluginHarness> StartAsync(Dictionary<string, string>? config = null)
    {
        var harness = new PluginHarness();
        var sink = Substitute.For<IDeviceEventSink>();
        sink.When(s => s.DeviceStateChangedAsync(Arg.Any<string>(), Arg.Any<CanonicalDevice>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()))
            .Do(call => { lock (harness.states) harness.states.Add(((string)call[0], (CanonicalDevice)call[1])); });
        sink.When(s => s.DeviceAvailabilityChangedAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()))
            .Do(call => { lock (harness.availability) harness.availability.Add(((string)call[0], (bool)call[1])); });
        sink.When(s => s.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()))
            .Do(call => { lock (harness.discovered) harness.discovered.Add((TypedDiscoveredDevice)call[0]); });

        var connection = Substitute.For<IMqttConnection>();
        connection.IsConnected.Returns(true);
        harness.Connection = connection;
        connection.When(c => c.PublishAsync(Arg.Any<MqttOutboundMessage>(), Arg.Any<CancellationToken>()))
            .Do(call => { lock (harness.published) harness.published.Add((MqttOutboundMessage)call[0]); });
        var egress = Substitute.For<IMqttEgress>();
        egress.CreateMqttConnection(Arg.Any<MqttConnectionOptions>()).Returns(call =>
        {
            harness.Options = call.Arg<MqttConnectionOptions>();
            return connection;
        });

        var host = LoneReplica.Host(sink, mqtt: egress);
        host.Logger.Returns(harness.logger);
        harness.Plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(), config ?? LoneReplica.Config(), host);
        await LoneReplica.StartAsync(harness.Plugin);
        return harness;
    }

    private sealed class WarningRecorder : ILogger
    {
        private readonly List<string> warnings = [];

        public IReadOnlyList<string> Warnings
        {
            get { lock (warnings) return warnings.ToArray(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                lock (warnings) warnings.Add(formatter(state, exception));
        }
    }
}
