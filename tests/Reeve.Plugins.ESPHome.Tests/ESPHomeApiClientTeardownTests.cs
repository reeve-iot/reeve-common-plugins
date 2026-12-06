using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ESPHomeApiClientTeardownTests
{
    [Fact]
    public async Task Disposing_a_client_whose_connection_loop_faulted_reports_the_fault()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        var logger = new RecordingLogger();
        var client = new ESPHomeApiClient("127.0.0.1", server.Port, password: null, logger);
        client.OnDisconnected += () => throw new InvalidOperationException("subscriber blew up");

        await client.StartAsync(CancellationToken.None);
        await WaitUntilConnectedAsync(client);

        var teardown = async () => await client.DisposeAsync();

        await teardown.Should().NotThrowAsync(
            "the plugin disposes every connection in one pass, so a throw here strands the ones behind it");
        logger.ReportedFaults.Should().ContainSingle().Which.Should().BeOfType<InvalidOperationException>(
            "teardown is where a fault escaping the loop would otherwise vanish with nothing failing loudly");
    }

    [Fact]
    public async Task Disposing_a_client_that_only_ended_in_cancellation_reports_nothing()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        var logger = new RecordingLogger();
        var client = new ESPHomeApiClient("127.0.0.1", server.Port, password: null, logger);

        await client.StartAsync(CancellationToken.None);
        await WaitUntilConnectedAsync(client);
        await client.DisposeAsync();

        logger.ReportedFaults.Should().BeEmpty(
            "the cancellation is disposal's own doing, so reporting it would bury the faults that matter");
    }

    [Fact]
    public async Task Closing_the_socket_under_a_pending_read_before_any_cancellation_reports_nothing()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        var logger = new RecordingLogger();
        await using var client = new ESPHomeApiClient("127.0.0.1", server.Port, password: null, logger);
        var handshakeAnswered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageReceived += (message, _, _) =>
        {
            if (message is HelloResponse) handshakeAnswered.TrySetResult();
            return Task.CompletedTask;
        };

        await client.StartAsync(CancellationToken.None);
        await handshakeAnswered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        client.DropConnection();
        await TestWaits.WaitUntilAsync(() => client.Generation == 2 && client.IsConnected, "the client to reconnect");

        logger.ReportedFaults.Should().BeEmpty(
            "a read our own close ended is the teardown we asked for, not a fault of the connection");
    }

    [Fact]
    public async Task A_handler_fault_that_happens_to_be_InvalidDataException_is_still_reported_as_a_fault()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        var logger = new RecordingLogger();
        await using var client = new ESPHomeApiClient("127.0.0.1", server.Port, password: null, logger);
        client.OnMessageReceived += (_, _, _) => throw new InvalidDataException("handler bug");

        await client.StartAsync(CancellationToken.None);
        await TestWaits.WaitUntilAsync(() => logger.ReportedFaults.Count > 0, "the handler fault to be reported");

        logger.ReportedFaults.Should().Contain(e => e is InvalidDataException && e.Message == "handler bug",
            "only the peer's own framing violations are expected enough to log without a stack trace");
    }

    private static async Task WaitUntilConnectedAsync(ESPHomeApiClient client)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!client.IsConnected && DateTimeOffset.UtcNow < deadline) await Task.Delay(20);
        client.IsConnected.Should().BeTrue("the fault only escapes a loop that reached a live socket");
    }
}

internal sealed class RecordingLogger : ILogger
{
    private readonly ConcurrentQueue<Exception?> faults = new();

    public IReadOnlyCollection<Exception?> ReportedFaults => faults;
    public ConcurrentQueue<string> Warnings { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (logLevel >= Microsoft.Extensions.Logging.LogLevel.Error) faults.Enqueue(exception);
        else if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning) Warnings.Enqueue(formatter(state, exception));
    }
}
