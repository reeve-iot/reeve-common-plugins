extern alias Z2mPlugin;
extern alias HaPlugin;
extern alias FrigatePlugin;

using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using Z2m = Z2mPlugin::Reeve.Plugins.Shared.Mqtt;
using Ha = HaPlugin::Reeve.Plugins.Shared.Mqtt;
using Frigate = FrigatePlugin::Reeve.Plugins.Shared.Mqtt;

namespace Reeve.Plugins.MqttClients.IntegrationTests;

public sealed record StatusTopic(string Topic, string Online, string Offline);

public interface IClientUnderTest : IAsyncDisposable
{
    bool IsConnected { get; }

    Task ConnectAsync(CancellationToken cancellationToken);

    Task SubscribeAsync(string filter, Action<string, string, bool> received, CancellationToken cancellationToken);

    Task PublishAsync(string topic, string payload, CancellationToken cancellationToken);
}

public sealed class ClientKind(string name, Func<string, string, int, StatusTopic?, IClientUnderTest> open)
{
    public IClientUnderTest Open(string clientId, string host, int port, StatusTopic? status = null) => open(clientId, host, port, status);

    public override string ToString() => name;

    public static IEnumerable<ClientKind> All =>
    [
        new("Zigbee2Mqtt", (id, host, port, status) => new Z2mClient(new Z2m.MqttNetConnection(
            new Z2m.MqttConnectionOptions("test", host, port,
                Will: status is null ? null : new Z2m.MqttWill(status.Topic, status.Offline),
                Birth: status is null ? null : new Z2m.MqttBirth(status.Topic, status.Online)),
            id, NullLogger.Instance, null, new MqttClientFactory().CreateMqttClient(), TimeProvider.System))),
        new("HaMqttDiscovery", (id, host, port, status) => new HaClient(new Ha.MqttNetConnection(
            new Ha.MqttConnectionOptions("test", host, port,
                Will: status is null ? null : new Ha.MqttWill(status.Topic, status.Offline),
                Birth: status is null ? null : new Ha.MqttBirth(status.Topic, status.Online)),
            id, NullLogger.Instance, null, new MqttClientFactory().CreateMqttClient(), TimeProvider.System))),
        new("FrigateEvents", (id, host, port, status) => new FrigateClient(new Frigate.MqttNetConnection(
            new Frigate.MqttConnectionOptions("test", host, port,
                Will: status is null ? null : new Frigate.MqttWill(status.Topic, status.Offline),
                Birth: status is null ? null : new Frigate.MqttBirth(status.Topic, status.Online)),
            id, NullLogger.Instance, null, new MqttClientFactory().CreateMqttClient(), TimeProvider.System))),
    ];

    private sealed class Z2mClient(Z2m.IMqttConnection connection) : IClientUnderTest
    {
        public bool IsConnected => connection.IsConnected;
        public Task ConnectAsync(CancellationToken cancellationToken) => connection.ConnectAsync(cancellationToken);
        public Task SubscribeAsync(string filter, Action<string, string, bool> received, CancellationToken cancellationToken) =>
            connection.SubscribeAsync(new Z2m.MqttSubscription(filter, Z2m.MqttReliability.AtLeastOnce, (m, _) =>
            {
                received(m.Topic, m.Payload, m.Retain);
                return Task.CompletedTask;
            }), cancellationToken);
        public Task PublishAsync(string topic, string payload, CancellationToken cancellationToken) =>
            connection.PublishAsync(new Z2m.MqttOutboundMessage(topic, payload, Z2m.MqttReliability.AtLeastOnce), cancellationToken);
        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }

    private sealed class HaClient(Ha.IMqttConnection connection) : IClientUnderTest
    {
        public bool IsConnected => connection.IsConnected;
        public Task ConnectAsync(CancellationToken cancellationToken) => connection.ConnectAsync(cancellationToken);
        public Task SubscribeAsync(string filter, Action<string, string, bool> received, CancellationToken cancellationToken) =>
            connection.SubscribeAsync(new Ha.MqttSubscription(filter, Ha.MqttReliability.AtLeastOnce, (m, _) =>
            {
                received(m.Topic, m.Payload, m.Retain);
                return Task.CompletedTask;
            }), cancellationToken);
        public Task PublishAsync(string topic, string payload, CancellationToken cancellationToken) =>
            connection.PublishAsync(new Ha.MqttOutboundMessage(topic, payload, Ha.MqttReliability.AtLeastOnce), cancellationToken);
        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }

    private sealed class FrigateClient(Frigate.IMqttConnection connection) : IClientUnderTest
    {
        public bool IsConnected => connection.IsConnected;
        public Task ConnectAsync(CancellationToken cancellationToken) => connection.ConnectAsync(cancellationToken);
        public Task SubscribeAsync(string filter, Action<string, string, bool> received, CancellationToken cancellationToken) =>
            connection.SubscribeAsync(new Frigate.MqttSubscription(filter, Frigate.MqttReliability.AtLeastOnce, (m, _) =>
            {
                received(m.Topic, m.Payload, m.Retain);
                return Task.CompletedTask;
            }), cancellationToken);
        public Task PublishAsync(string topic, string payload, CancellationToken cancellationToken) =>
            connection.PublishAsync(new Frigate.MqttOutboundMessage(topic, payload, Frigate.MqttReliability.AtLeastOnce), cancellationToken);
        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }
}
