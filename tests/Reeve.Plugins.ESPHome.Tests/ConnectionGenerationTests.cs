using System.Collections.Concurrent;
using AwesomeAssertions;
using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ConnectionGenerationTests
{
    [Fact]
    public async Task A_reconnect_hands_its_messages_a_generation_of_their_own()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        var generations = new ConcurrentQueue<int>();
        await using var client = new ESPHomeApiClient("127.0.0.1", server.Port, null, NullLogger.Instance);
        client.OnMessageReceived += (_, generation, _) =>
        {
            generations.Enqueue(generation);
            return Task.CompletedTask;
        };

        using var cts = new CancellationTokenSource();
        await client.StartAsync(cts.Token);
        await TestWaits.WaitUntilAsync(() => !generations.IsEmpty, "the first connection's messages");
        var first = generations.First();

        server.DropConnections();
        await TestWaits.WaitUntilAsync(
            () => generations.Any(g => g > first), "a message read on the reconnected socket", TimeSpan.FromSeconds(30));

        await cts.CancelAsync();

        generations.Should().Contain(g => g > first,
            "a message read after a reconnect cannot share the generation the previous loop stamps on its own");
    }
}
