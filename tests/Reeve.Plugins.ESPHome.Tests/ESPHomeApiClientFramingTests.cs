using System.Collections.Concurrent;
using AwesomeAssertions;
using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ESPHomeApiClientFramingTests
{
    private static readonly byte[] PingResponseFrame = [0x00, 0x00, 0x08];

    public static TheoryData<string, byte[]> ViolatingFrames => new()
    {
        { "a preamble other than 0x00", [0xFF] },
        { "a length past the 65535-byte frame limit", [0x00, 0x80, 0x80, 0x04, 0x08] },
        { "a 256 MiB length", [0x00, 0x80, 0x80, 0x80, 0x80, 0x01, 0x08] },
        { "a varint longer than five bytes", [0x00, 0x80, 0x80, 0x80, 0x80, 0x80, 0x00, 0x08] },
        { "a varint that overflows 32 bits", [0x00, 0x00, 0x88, 0x80, 0x80, 0x80, 0x10] },
    };

    [Theory]
    [MemberData(nameof(ViolatingFrames))]
    public async Task A_frame_that_breaks_the_wire_format_resets_the_connection(string violation, byte[] frame)
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        var delivered = new ConcurrentQueue<(IMessage Message, int Generation)>();
        await using var client = new ESPHomeApiClient("127.0.0.1", server.Port, null, NullLogger.Instance);
        client.OnMessageReceived += (message, generation, _) =>
        {
            delivered.Enqueue((message, generation));
            return Task.CompletedTask;
        };

        await client.StartAsync(CancellationToken.None);
        await TestWaits.WaitUntilAsync(() => delivered.Any(d => d.Message is HelloResponse), "the first HelloResponse");
        await server.PushRawBytesAsync([.. frame, .. PingResponseFrame]);

        await TestWaits.WaitUntilAsync(
            () => client.Generation > 1, $"the client to reset the connection after {violation}", TimeSpan.FromSeconds(10));
        delivered.Should().NotContain(d => d.Message is PingResponse && d.Generation == 1,
            $"after {violation} nothing further on that stream can be framed correctly");
    }

    [Fact]
    public async Task The_largest_frame_the_client_accepts_is_read_and_the_stream_stays_in_step()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        var delivered = new ConcurrentQueue<(IMessage Message, int Generation)>();
        await using var client = new ESPHomeApiClient("127.0.0.1", server.Port, null, NullLogger.Instance);
        client.OnMessageReceived += (message, generation, _) =>
        {
            delivered.Enqueue((message, generation));
            return Task.CompletedTask;
        };

        await client.StartAsync(CancellationToken.None);
        await TestWaits.WaitUntilAsync(() => delivered.Any(d => d.Message is HelloResponse), "the first HelloResponse");
        byte[] header = [0x00, 0xFF, 0xFF, 0x03, 0xE7, 0x07];
        await server.PushRawBytesAsync([.. header, .. new byte[ushort.MaxValue], .. PingResponseFrame]);

        await TestWaits.WaitUntilAsync(
            () => delivered.Any(d => d.Message is PingResponse), "the frame after the largest legal one");
        delivered.Should().Contain(d => d.Message is PingResponse && d.Generation == 1,
            "a legal frame, however large, must not cost the connection");
    }

    [Fact]
    public async Task A_node_that_breaks_the_framing_on_every_connection_is_retried_ever_more_slowly()
    {
        await using var server = new MockESPHomeServer(bytesOnAccept: [0xFF]);
        server.Start();
        var logger = new RecordingLogger();
        var connectedAt = new ConcurrentQueue<DateTime>();
        await using var client = new ESPHomeApiClient("127.0.0.1", server.Port, null, logger);
        client.OnConnected += () => connectedAt.Enqueue(DateTime.UtcNow);

        await client.StartAsync(CancellationToken.None);
        await TestWaits.WaitUntilAsync(() => connectedAt.Count >= 3, "three connection attempts");

        var at = connectedAt.ToArray();
        (at[2] - at[1]).Should().BeGreaterThan(TimeSpan.FromSeconds(1.5),
            "a connection that never framed one message was never healthy, so its loss must not reset the backoff");
        logger.ReportedFaults.Should().BeEmpty(
            "a node speaking another framing is an expected condition, reported once per attempt as a warning");
    }
}
