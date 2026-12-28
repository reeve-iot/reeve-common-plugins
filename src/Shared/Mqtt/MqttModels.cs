namespace Reeve.Plugins.Shared.Mqtt;

internal enum MqttReliability
{
    AtMostOnce = 0,
    AtLeastOnce = 1,
    ExactlyOnce = 2,
}

internal sealed record MqttOutboundMessage(
    string Topic,
    string Payload,
    MqttReliability Reliability = MqttReliability.AtMostOnce,
    bool Retain = false,
    int? ExpirySeconds = null);

internal sealed record MqttInboundMessage(string Topic, string Payload)
{
    public bool Retain { get; init; }
}

internal sealed record MqttSubscription(
    string TopicFilter,
    MqttReliability Reliability,
    Func<MqttInboundMessage, CancellationToken, Task> Handler);

internal sealed record MqttWill(
    string Topic,
    string Payload,
    MqttReliability Reliability = MqttReliability.AtLeastOnce,
    bool Retain = true);

internal sealed record MqttBirth(
    string Topic,
    string Payload,
    MqttReliability Reliability = MqttReliability.AtLeastOnce,
    bool Retain = true);

internal sealed record MqttConnectionOptions(
    string Role,
    string Host,
    int Port,
    MqttWill? Will = null,
    MqttBirth? Birth = null,
    bool UseTls = false,
    bool UseMqtt5 = false,
    string? Username = null,
    string? Password = null,
    string? CaFilePath = null);

internal interface IMqttConnection : IAsyncDisposable
{
    bool IsConnected { get; }

    bool LoginRefused { get; }

    Task ConnectAsync(CancellationToken cancellationToken);

    Task PublishAsync(MqttOutboundMessage message, CancellationToken cancellationToken);

    Task SubscribeAsync(MqttSubscription subscription, CancellationToken cancellationToken);

    Task UnsubscribeAsync(string topicFilter, CancellationToken cancellationToken);
}

internal static class MqttHealth
{
    public static string LoginRefused(string? host, int port) =>
        $"The MQTT broker {host}:{port} refuses the login. Check the user name and password.";
}

internal interface IMqttBroker
{
    IMqttConnection Open(MqttConnectionOptions options);
}
