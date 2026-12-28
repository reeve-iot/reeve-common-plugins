using Microsoft.Extensions.Logging;
using Reeve.Plugins.Shared.Mqtt;

namespace Reeve.Plugins.Zigbee2Mqtt;

internal sealed class Zigbee2MqttBrokerLink(
    Guid instanceId,
    Zigbee2MqttSettings settings,
    ILogger logger,
    Func<CancellationToken, Task> onLinkLostAsync,
    Func<CancellationToken, Task> onLinkRestoredAsync,
    Func<string, string, bool, CancellationToken, Task> onMessageAsync)
{
    private const int MaxInvalidSlashNamesRemembered = 256;

    private readonly SemaphoreSlim publishLock = new(1, 1);
    private readonly HashSet<string> _slashSubscriptions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _invalidSlashNamesLogged = new(StringComparer.Ordinal);
    private volatile IMqttConnection? _connection;

    public IMqttConnection? Connection => _connection;

    public IMqttConnection Open(IMqttBroker broker)
    {
        var opts = new MqttConnectionOptions(
            Role: $"zigbee2mqtt-{instanceId:N}",
            Host: settings.Host!,
            Port: settings.Port,
            UseTls: settings.UseTls,
            UseMqtt5: settings.UseMqtt5,
            Username: settings.Username,
            Password: settings.Password,
            CaFilePath: settings.CaFilePath,
            LinkLost: onLinkLostAsync,
            LinkRestored: onLinkRestoredAsync);

        var connection = broker.Open(opts);
        _connection = connection;
        return connection;
    }

    public async Task SubscribeAndConnectAsync(IMqttConnection connection, CancellationToken cancellationToken)
    {
        var prefix = settings.TopicPrefix;
        foreach (var filter in new[]
                 {
                     $"{prefix}/bridge/state",
                     $"{prefix}/bridge/devices",
                     $"{prefix}/bridge/event",
                     $"{prefix}/bridge/response/device/remove",
                     $"{prefix}/+",
                     $"{prefix}/+/availability",
                 })
        {
            await connection.SubscribeAsync(Subscription(filter), cancellationToken);
        }

        await connection.ConnectAsync(cancellationToken);
    }

    public IMqttConnection? Detach()
    {
        var connection = _connection;
        _connection = null;
        return connection;
    }

    public IMqttConnection RequireConnected()
    {
        var connection = _connection;
        if (connection is null || !connection.IsConnected)
        {
            throw new MqttNotConnectedException("MQTT client is not connected.");
        }

        return connection;
    }

    public async Task ResubscribeBridgeDevicesAsync(IMqttConnection connection, CancellationToken cancellationToken)
    {
        var topic = $"{settings.TopicPrefix}/bridge/devices";
        await connection.UnsubscribeAsync(topic, cancellationToken);
        await connection.SubscribeAsync(Subscription(topic), cancellationToken);
    }

    public async Task PublishSetAsync(string deviceSourceId, string payloadJson, CancellationToken cancellationToken)
    {
        var connection = RequireConnected();

        var sanitizedSourceId = ValidateMqttTopicName(deviceSourceId);

        await publishLock.WaitAsync(cancellationToken);
        try
        {
            var prefix = settings.TopicPrefix;
            await connection.PublishAsync(
                new MqttOutboundMessage($"{prefix}/{sanitizedSourceId}/set", payloadJson, MqttReliability.AtLeastOnce,
                    ExpirySeconds: settings.CommandExpirySeconds),
                cancellationToken);
        }
        finally
        {
            publishLock.Release();
        }
    }

    internal static string ValidateMqttTopicName(string topicName)
    {
        if (string.IsNullOrWhiteSpace(topicName))
        {
            throw new ArgumentException("MQTT topic name cannot be null or empty.", nameof(topicName));
        }

        var trimmed = topicName.Trim();
        if (trimmed.IndexOfAny(['+', '#', '\0']) >= 0 || trimmed.StartsWith('/') || trimmed.EndsWith('/')
            || trimmed.Contains("//", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The device id cannot be used in an MQTT topic: it holds a wildcard (+ or #), a NUL character or an empty topic level.",
                nameof(topicName));
        }

        return trimmed;
    }

    public async Task UpdateSlashSubscriptionsAsync(HashSet<string> names, CancellationToken cancellationToken)
    {
        if (_connection is null) return;
        var connection = _connection;
        var prefix = settings.TopicPrefix;
        foreach (var removed in _slashSubscriptions.Where(name => !names.Contains(name)).ToArray())
        {
            await connection.UnsubscribeAsync($"{prefix}/{removed}", cancellationToken);
            await connection.UnsubscribeAsync($"{prefix}/{removed}/availability", cancellationToken);
            _slashSubscriptions.Remove(removed);
        }
        foreach (var added in names.Where(name => name.Contains('/') && !_slashSubscriptions.Contains(name)))
        {
            await SubscribeSlashNameAsync(connection, added, cancellationToken);
        }
    }

    public void ForgetSlashSubscriptions()
    {
        _slashSubscriptions.Clear();
        _invalidSlashNamesLogged.Clear();
    }

    private async Task SubscribeSlashNameAsync(IMqttConnection connection, string added, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(added) || added.IndexOfAny(['+', '#', '\0']) >= 0)
        {
            if (_invalidSlashNamesLogged.Count < MaxInvalidSlashNamesRemembered && _invalidSlashNamesLogged.Add(added))
            {
                logger.LogWarning("[Zigbee2Mqtt:{InstanceId}] Skipping friendly name that cannot be used in MQTT filters.", instanceId);
            }
            return;
        }

        if (added.Count(character => character == '/') == 1 &&
            added.EndsWith("/availability", StringComparison.OrdinalIgnoreCase))
        {
            _slashSubscriptions.Add(added);
            return;
        }

        try
        {
            var prefix = settings.TopicPrefix;
            await connection.SubscribeAsync(Subscription($"{prefix}/{added}"), cancellationToken);
            await connection.SubscribeAsync(Subscription($"{prefix}/{added}/availability"), cancellationToken);
            _slashSubscriptions.Add(added);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "[Zigbee2Mqtt:{InstanceId}] Could not subscribe to friendly name {FriendlyName}; it will be retried.", instanceId, added);
        }
    }

    private MqttSubscription Subscription(string filter) =>
        new(filter, MqttReliability.AtLeastOnce, (inbound, ct) => onMessageAsync(inbound.Topic, inbound.Payload, inbound.Retain, ct));
}
