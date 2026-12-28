using System.Collections.Concurrent;
using MQTTnet;
using MQTTnet.Protocol;

namespace Reeve.Plugins.MqttClients.IntegrationTests;

internal static class BrokerTraffic
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    public static ConcurrentQueue<(string Topic, string Payload)> Listen(IMqttClient observer)
    {
        var heard = new ConcurrentQueue<(string, string)>();
        observer.ApplicationMessageReceivedAsync += args =>
        {
            heard.Enqueue((args.ApplicationMessage.Topic, args.ApplicationMessage.ConvertPayloadToString()));
            return Task.CompletedTask;
        };
        return heard;
    }

    public static Task PublishAsync(IMqttClient client, string topic, string payload, bool retain, CancellationToken ct) =>
        client.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithRetainFlag(retain)
            .Build(), ct);

    public static Task Eventually(Func<bool> condition, CancellationToken ct) =>
        Eventually(() => Task.FromResult(condition()), ct);

    public static async Task Eventually(Func<Task<bool>> condition, CancellationToken ct)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bound.CancelAfter(Bound);
        while (!await condition())
            await Task.Delay(TimeSpan.FromMilliseconds(20), bound.Token);
    }
}
