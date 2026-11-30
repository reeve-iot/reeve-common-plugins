using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class MockESPHomeServerTeardownTests
{
    [Fact]
    public async Task Disposing_a_server_whose_listen_loop_was_cancelled_completes_quietly_and_frees_the_port()
    {
        using var lifetime = new CancellationTokenSource();
        lifetime.Cancel();
        var server = new MockESPHomeServer();
        server.Start(lifetime.Token);
        var port = server.Port;

        var teardown = async () => await server.DisposeAsync();

        await teardown.Should().NotThrowAsync(
            "teardown cancels the listen loop itself, so its cancellation is the expected end and not a fault");
        Rebinding(port).Should().NotThrow(
            "teardown must stop the listener on every path, or the port stays bound for the rest of the run");
    }

    private static Action Rebinding(int port) => () =>
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        listener.Stop();
    };
}
