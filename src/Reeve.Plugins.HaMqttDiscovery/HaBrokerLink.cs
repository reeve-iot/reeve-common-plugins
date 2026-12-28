using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Shared.Mqtt;

namespace Reeve.Plugins.HaMqttDiscovery;

internal sealed partial class HaBrokerLink(
    Guid instanceId,
    HaMqttDiscoverySettings settings,
    IPluginHostServices hostServices,
    ILogger logger,
    MqttDeviceAvailability availability,
    Func<string, string, bool, CancellationToken, Task> onMessage)
{
    private volatile IMqttConnection? _connection;

    public IMqttConnection? Connection => _connection;

    public IMqttConnection Open() =>
        (hostServices.TryGet<IMqttBroker>() ?? new MqttNetBroker(hostServices, instanceId)).Open(new MqttConnectionOptions(
            Role: "ha-mqtt-discovery",
            Host: settings.Host,
            Port: settings.Port,
            Will: new MqttWill(settings.StatusTopic, "offline", MqttReliability.AtLeastOnce, Retain: true),
            Birth: new MqttBirth(settings.StatusTopic, "online", MqttReliability.AtLeastOnce, Retain: true),
            UseTls: settings.UseTls,
            UseMqtt5: settings.UseMqtt5,
            Username: settings.Username,
            Password: settings.Password,
            CaFilePath: settings.CaFilePath,
            LinkLost: availability.LinkLostAsync,
            LinkRestored: availability.LinkRestoredAsync));

    public void Attach(IMqttConnection connection) => _connection = connection;

    public IMqttConnection? Detach()
    {
        var connection = _connection;
        _connection = null;
        return connection;
    }

    public async Task ConnectAsync(IMqttConnection connection, CancellationToken cancellationToken)
    {
        await connection.ConnectAsync(cancellationToken);
        foreach (var filter in ConfigFilters())
        {
            await connection.SubscribeAsync(
                new MqttSubscription(filter, MqttReliability.AtLeastOnce,
                    (inbound, ct) => HandleAsync(connection, inbound, ct)),
                cancellationToken);
        }
    }

    private string[] ConfigFilters() => [$"{settings.DiscoveryPrefix}/+/+/config", $"{settings.DiscoveryPrefix}/+/+/+/config"];

    public async Task CloseAsync(IMqttConnection connection)
    {
        try
        {
            await connection.DisposeAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[HaDiscovery:{Id}] Closing the MQTT connection failed.", instanceId);
        }
    }

    private Task HandleAsync(IMqttConnection connection, MqttInboundMessage inbound, CancellationToken cancellationToken) =>
        ReferenceEquals(_connection, connection)
            ? onMessage(inbound.Topic, inbound.Payload, inbound.Retain, cancellationToken)
            : Task.CompletedTask;

    public async Task SubscribeDeviceTopicAsync(IMqttConnection connection, string topic, bool isAvailabilityTopic, CancellationToken cancellationToken)
    {
        try
        {
            await connection.SubscribeAsync(
                new MqttSubscription(topic, MqttReliability.AtLeastOnce,
                    (inbound, ct) => HandleAsync(connection, inbound, ct)),
                cancellationToken);
            LogTopicSubscribed(logger, instanceId, isAvailabilityTopic ? "availability" : "state", topic);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "[HaDiscovery:{Id}] Failed to subscribe to topic {Topic}.", instanceId, topic);
        }
    }

    public async Task UnsubscribeAsync(IReadOnlyCollection<string> topics, CancellationToken cancellationToken)
    {
        if (_connection is not { } connection) return;
        foreach (var topic in topics)
        {
            try
            {
                await connection.UnsubscribeAsync(topic, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug(ex, "[HaDiscovery:{Id}] Could not unsubscribe from topic {Topic}; the next reconnect drops it.", instanceId, HaLogText.Safe(topic));
                }
            }
        }
    }

    public async Task RepublishBirthAsync(IMqttConnection? candidate, CancellationToken cancellationToken)
    {
        var connection = Connected(candidate);
        LogResyncTriggered(logger, instanceId);
        await connection.PublishAsync(
            new MqttOutboundMessage(settings.StatusTopic, "online", MqttReliability.AtLeastOnce, Retain: true),
            cancellationToken);
    }

    public Task PublishCommandAsync(IMqttConnection connection, string topic, string payload, CancellationToken cancellationToken) =>
        connection.PublishAsync(
            new MqttOutboundMessage(topic, payload, MqttReliability.AtLeastOnce, Retain: false,
                ExpirySeconds: settings.CommandExpirySeconds),
            cancellationToken);

    public static IMqttConnection Connected(IMqttConnection? connection) =>
        connection is { IsConnected: true }
            ? connection
            : throw new InvalidOperationException("MQTT client is not connected.");

    [LoggerMessage(Level = LogLevel.Information, Message = "[HaDiscovery:{Id}] Resync triggered — re-publishing discovery birth.")]
    private static partial void LogResyncTriggered(ILogger logger, Guid id);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[HaDiscovery:{Id}] Subscribed to {Kind} topic {Topic}.")]
    private static partial void LogTopicSubscribed(ILogger logger, Guid id, string kind, string topic);
}
