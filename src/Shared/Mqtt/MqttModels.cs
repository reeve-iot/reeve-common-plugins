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
    string? CaFilePath = null,
    Func<CancellationToken, Task>? LinkLost = null,
    Func<CancellationToken, Task>? LinkRestored = null);

internal interface IMqttConnection : IAsyncDisposable
{
    bool IsConnected { get; }

    MqttConnectRefusal ConnectRefusal { get; }

    int RefusedSubscriptions { get; }

    Task ConnectAsync(CancellationToken cancellationToken);

    Task PublishAsync(MqttOutboundMessage message, CancellationToken cancellationToken);

    Task SubscribeAsync(MqttSubscription subscription, CancellationToken cancellationToken);

    Task UnsubscribeAsync(string topicFilter, CancellationToken cancellationToken);
}

internal enum MqttConnectRefusal
{
    None = 0,
    Login,
    ProtocolVersion,
}

internal sealed class MqttPublishRefusedException(string reason)
    : InvalidOperationException($"The MQTT broker does not allow this message ({reason}), so it was not delivered.");

internal static class MqttHealth
{
    public static string? Problem(IMqttConnection? connection, string? host, int port, bool usesMqtt5) => connection switch
    {
        { ConnectRefusal: MqttConnectRefusal.Login } => $"The MQTT broker {host}:{port} refuses the login. Check the user name and password.",
        { ConnectRefusal: MqttConnectRefusal.ProtocolVersion } when usesMqtt5 =>
            $"The MQTT broker {host}:{port} does not accept MQTT 5. Turn \"Use MQTT 5\" off.",
        { ConnectRefusal: MqttConnectRefusal.ProtocolVersion } =>
            $"The MQTT broker {host}:{port} does not accept MQTT 3.1.1. Turn \"Use MQTT 5\" on.",
        not { IsConnected: true } => $"Connecting to MQTT broker {host}:{port}.",
        { RefusedSubscriptions: > 0 and var refused } =>
            $"Connected to {host}:{port}, but the broker refuses {refused} subscription(s), so what arrives there is missing. "
            + "Check what the broker lets this user read; the log names the topics.",
        _ => null,
    };
}

internal interface IMqttBroker
{
    IMqttConnection Open(MqttConnectionOptions options);
}
