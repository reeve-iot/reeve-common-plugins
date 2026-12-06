using System.Collections.Concurrent;
using AwesomeAssertions;
using Google.Protobuf;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ESPHomeApiClientReconnectTests
{
    private static readonly byte[] PingResponseFrame = [0x00, 0x00, 0x08];

    [Fact]
    public async Task A_receive_loop_orphaned_by_a_failed_handshake_never_reads_the_next_connection()
    {
        await using var server = new MockESPHomeServer(bytesOnAccept: PingResponseFrame);
        server.Start();
        var delivered = new ConcurrentQueue<(IMessage Message, int Generation)>();
        var releaseOrphan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new RecordingLogger();
        await using var client = new ESPHomeApiClient("127.0.0.1", server.Port, null, logger);
        client.OnConnected += () =>
        {
            if (client.Generation == 1) server.AcceptBytesWritten.Wait(TimeSpan.FromSeconds(10));
        };
        client.OnMessageReceived += async (message, generation, _) =>
        {
            delivered.Enqueue((message, generation));
            if (generation != 1) return;
            client.DropConnection();
            await releaseOrphan.Task;
        };

        await client.StartAsync(CancellationToken.None);
        await TestWaits.WaitUntilAsync(
            () => delivered.Any(d => d.Message is HelloResponse && d.Generation == 2), "the second connection's handshake");
        releaseOrphan.SetResult();
        const int pings = 5;
        for (var i = 0; i < pings; i++) await client.SendMessageAsync(new PingRequest(), CancellationToken.None);

        await TestWaits.WaitUntilAsync(
            () => delivered.Count(d => d.Message is PingResponse && d.Generation == 2) > pings || client.Generation > 2,
            "every pong on the second connection, or its reset", TimeSpan.FromSeconds(10));
        server.ReceivedMessages.OfType<HelloRequest>().Should().ContainSingle(
            "the first connection's Hello must fail, or its receive loop was never orphaned");
        client.Generation.Should().Be(2, "no other reader may take bytes from the live connection and desync it");
        delivered.Where(d => d.Generation == 1).Should().ContainSingle(
            "the orphaned loop delivers only the frame it read from its own socket");
        logger.ReportedFaults.Should().BeEmpty("a loop whose connection was replaced ends quietly, not on a dead socket");
    }

    [Fact]
    public async Task A_node_that_closes_every_connection_before_sending_a_message_is_retried_ever_more_slowly()
    {
        await using var server = new MockESPHomeServer(closeOnHello: true);
        server.Start();
        var logger = new RecordingLogger();
        var connectedAt = new ConcurrentQueue<DateTime>();
        await using var client = new ESPHomeApiClient("127.0.0.1", server.Port, null, logger);
        client.OnConnected += () => connectedAt.Enqueue(DateTime.UtcNow);

        await client.StartAsync(CancellationToken.None);
        await TestWaits.WaitUntilAsync(() => connectedAt.Count >= 3, "three connection attempts");

        var at = connectedAt.ToArray();
        (at[1] - at[0]).Should().BeGreaterThan(TimeSpan.FromSeconds(0.5),
            "a clean close before any message is a failed connection, not a healthy one to redial at once");
        (at[2] - at[1]).Should().BeGreaterThan(TimeSpan.FromSeconds(1.5), "each such failure must grow the backoff");
        logger.Warnings.Should().HaveCountGreaterThanOrEqualTo(2, "each refused attempt is reported to the operator");
    }

    [Fact]
    public async Task A_node_that_answers_and_then_rejects_the_password_is_not_redialled_at_once()
    {
        await using var server = new MockESPHomeServer(rejectPassword: true);
        server.Start();
        var connectedAt = new ConcurrentQueue<DateTime>();
        await using var client = new ESPHomeApiClient("127.0.0.1", server.Port, "wrong", new RecordingLogger());
        client.OnConnected += () => connectedAt.Enqueue(DateTime.UtcNow);
        client.OnMessageReceived += async (message, _, _) =>
        {
#pragma warning disable CS0612
            if (message is HelloResponse)
            {
                await client.SendMessageAsync(new AuthenticationRequest { Password = "wrong" }, CancellationToken.None);
            }
#pragma warning restore CS0612
        };

        await client.StartAsync(CancellationToken.None);
        await TestWaits.WaitUntilAsync(() => connectedAt.Count >= 3, "three connection attempts");

        var at = connectedAt.ToArray();
        (at[1] - at[0]).Should().BeGreaterThan(TimeSpan.FromSeconds(0.5),
            "a connection that ended on a refusal must wait before redialling, however far it got");
        (at[2] - at[1]).Should().BeGreaterThan(TimeSpan.FromSeconds(0.5));
    }

    [Fact]
    public async Task Disposing_a_client_whose_connection_never_framed_a_message_warns_of_nothing()
    {
        await using var server = new MockESPHomeServer(answerNothing: true);
        server.Start();
        var logger = new RecordingLogger();
        var client = new ESPHomeApiClient("127.0.0.1", server.Port, null, logger);

        await client.StartAsync(CancellationToken.None);
        await TestWaits.WaitUntilAsync(
            () => server.ReceivedMessages.OfType<HelloRequest>().Any(), "the Hello to reach the silent node");
        await client.DisposeAsync();

        logger.Warnings.Should().BeEmpty("the connection ended because disposal asked it to, not because it failed");
        logger.ReportedFaults.Should().BeEmpty();
    }
}
