using System.Collections.Concurrent;
using AwesomeAssertions;
using MQTTnet;
using MQTTnet.Protocol;
using Xunit;

namespace Reeve.Plugins.MqttClients.IntegrationTests;

[Collection(MosquittoCollection.Name)]
public sealed class BrokerClientTests(MosquittoFixture broker)
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    public static TheoryData<string> Kinds => new(ClientKind.All.Select(kind => kind.ToString()));

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_subscription_receives_the_retained_message_and_then_live_ones(string kind)
    {
        broker.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        var root = $"test/{Guid.NewGuid():N}";
        using var observer = await broker.ObserverAsync($"observer-{Guid.NewGuid():N}", ct);
        await PublishAsync(observer, $"{root}/a", "kept", retain: true, ct);
        var received = new ConcurrentQueue<(string Topic, string Payload, bool Retain)>();
        await using var client = Open(kind);
        await client.SubscribeAsync($"{root}/+", (topic, payload, retain) => received.Enqueue((topic, payload, retain)), ct);

        await client.ConnectAsync(ct);
        await Eventually(() => received.Count == 1, ct);
        await PublishAsync(observer, $"{root}/b", "live", retain: false, ct);
        await Eventually(() => received.Count == 2, ct);

        received.Should().Equal(($"{root}/a", "kept", true), ($"{root}/b", "live", false));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_publish_reaches_the_broker(string kind)
    {
        broker.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        var topic = $"test/{Guid.NewGuid():N}";
        using var observer = await broker.ObserverAsync($"observer-{Guid.NewGuid():N}", ct);
        var heard = Listen(observer);
        await observer.SubscribeAsync(topic, MqttQualityOfServiceLevel.AtLeastOnce, ct);
        await using var client = Open(kind);
        await client.ConnectAsync(ct);
        await Eventually(() => client.IsConnected, ct);

        await client.PublishAsync(topic, "hello", ct);

        await Eventually(() => heard.Contains((topic, "hello")), ct);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task After_the_broker_drops_the_session_the_client_reconnects_and_subscribes_again(string kind)
    {
        broker.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        var topic = $"test/{Guid.NewGuid():N}";
        var clientId = $"client-{Guid.NewGuid():N}";
        var received = new ConcurrentQueue<string>();
        await using var client = Open(kind, clientId);
        await client.SubscribeAsync(topic, (_, payload, _) => received.Enqueue(payload), ct);
        await client.ConnectAsync(ct);
        await Eventually(() => client.IsConnected, ct);

        using (var usurper = await broker.ObserverAsync(clientId, ct))
        {
            await Eventually(() => !client.IsConnected, ct);
            await usurper.DisconnectAsync(cancellationToken: ct);
        }

        await Eventually(() => client.IsConnected, ct);
        using var observer = await broker.ObserverAsync($"observer-{Guid.NewGuid():N}", ct);
        await PublishAsync(observer, topic, "after", retain: false, ct);
        await Eventually(() => received.Contains("after"), ct);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task The_status_topic_reads_online_while_connected_and_offline_after_dispose(string kind)
    {
        broker.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        var status = new StatusTopic($"test/{Guid.NewGuid():N}/status", "online", "offline");
        using var observer = await broker.ObserverAsync($"observer-{Guid.NewGuid():N}", ct);
        var heard = Listen(observer);
        await observer.SubscribeAsync(status.Topic, MqttQualityOfServiceLevel.AtLeastOnce, ct);
        var client = Open(kind, status: status);

        await client.ConnectAsync(ct);
        await Eventually(() => heard.Contains((status.Topic, "online")), ct);
        await client.DisposeAsync();

        await Eventually(() => heard.Contains((status.Topic, "offline")), ct);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_late_offline_on_the_status_topic_is_answered_with_online(string kind)
    {
        broker.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        var status = new StatusTopic($"test/{Guid.NewGuid():N}/status", "online", "offline");
        using var observer = await broker.ObserverAsync($"observer-{Guid.NewGuid():N}", ct);
        var heard = Listen(observer);
        await observer.SubscribeAsync(status.Topic, MqttQualityOfServiceLevel.AtLeastOnce, ct);
        await using var client = Open(kind, status: status);
        await client.ConnectAsync(ct);
        await Eventually(() => heard.Count(h => h == (status.Topic, "online")) == 1, ct);

        await PublishAsync(observer, status.Topic, "offline", retain: true, ct);

        await Eventually(() => heard.Count(h => h == (status.Topic, "online")) == 2, ct);
    }

    private IClientUnderTest Open(string kind, string? clientId = null, StatusTopic? status = null) =>
        ClientKind.All.Single(k => k.ToString() == kind)
            .Open(clientId ?? $"client-{Guid.NewGuid():N}", broker.Host, broker.Port, status);

    private static ConcurrentQueue<(string Topic, string Payload)> Listen(IMqttClient observer)
    {
        var heard = new ConcurrentQueue<(string, string)>();
        observer.ApplicationMessageReceivedAsync += args =>
        {
            heard.Enqueue((args.ApplicationMessage.Topic, args.ApplicationMessage.ConvertPayloadToString()));
            return Task.CompletedTask;
        };
        return heard;
    }

    private static Task PublishAsync(IMqttClient client, string topic, string payload, bool retain, CancellationToken ct) =>
        client.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithRetainFlag(retain)
            .Build(), ct);

    private static async Task Eventually(Func<bool> condition, CancellationToken ct)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bound.CancelAfter(Bound);
        while (!condition())
            await Task.Delay(TimeSpan.FromMilliseconds(20), bound.Token);
    }
}
