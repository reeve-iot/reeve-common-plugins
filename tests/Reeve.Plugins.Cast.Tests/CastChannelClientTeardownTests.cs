using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Reeve.Plugins.Cast.Tests;

public sealed class CastChannelClientTeardownTests
{
    [Fact]
    public async Task Disposing_a_client_whose_disconnect_subscriber_throws_reports_it_and_still_completes()
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();
        var logger = new RecordingLogger();
        var client = new CastChannelClient("127.0.0.1", receiver.Port, heartbeatSeconds: 5, logger)
        {
            Authenticator = CastTestPki.Default.Authenticator(),
        };
        client.OnDisconnected += () => throw new InvalidOperationException("subscriber blew up");

        await client.StartAsync(CancellationToken.None);
        await WaitUntilConnectedAsync(client);

        var teardown = async () => await client.DisposeAsync();

        await teardown.Should().NotThrowAsync(
            "the plugin disposes every connection in one pass, so a throw here strands the ones behind it");
        logger.ReportedFaults.Should().ContainSingle().Which.Should().BeOfType<InvalidOperationException>(
            "a subscriber that threw is a defect, and teardown is where it would otherwise go unseen");
    }

    [Fact]
    public async Task Disposing_a_client_that_only_ended_in_cancellation_reports_nothing()
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();
        var logger = new RecordingLogger();
        var client = new CastChannelClient("127.0.0.1", receiver.Port, heartbeatSeconds: 5, logger)
        {
            Authenticator = CastTestPki.Default.Authenticator(),
        };

        await client.StartAsync(CancellationToken.None);
        await WaitUntilConnectedAsync(client);
        await client.DisposeAsync();

        logger.ReportedFaults.Should().BeEmpty(
            "the cancellation is disposal's own doing, so reporting it would bury the faults that matter");
    }

    private static async Task WaitUntilConnectedAsync(CastChannelClient client)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!client.IsConnected && DateTimeOffset.UtcNow < deadline) await Task.Delay(20);
        client.IsConnected.Should().BeTrue("the disconnect only fires for a loop that reached a live socket");
    }
}

internal sealed class RecordingLogger : ILogger
{
    public List<Exception?> ReportedFaults { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (logLevel >= LogLevel.Error) ReportedFaults.Add(exception);
    }
}
