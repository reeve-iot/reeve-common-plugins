using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.Cast.Tests;

public sealed class CastHardeningTests
{
    private static CastDeviceConnection NewConnection() => new(
        "cast-1", "TV", "127.0.0.1", 8009, 5,
        Substitute.For<IPluginHostServices>(), null, NullLogger.Instance, () => Task.CompletedTask,
        CastTestPki.Default.Authenticator(), allowUnverifiedDevices: false, new CastDeviceIdentity(), TimeProvider.System);

    private static string Status(params (object AppId, object Name)[] apps)
    {
        var list = new JsonArray();
        foreach (var (appId, name) in apps)
            list.Add(new JsonObject { ["appId"] = JsonValue.Create(appId), ["displayName"] = JsonValue.Create(name) });
        return new JsonObject { ["status"] = new JsonObject { ["applications"] = list } }.ToJsonString();
    }

    [Fact]
    public async Task Apps_learned_from_receiver_status_are_capped()
    {
        await using var conn = NewConnection();

        var apps = Enumerable.Range(0, CastDeviceConnection.MaxSeenApps + 50)
            .Select(i => ((object)$"APP{i}", (object)$"App {i}"))
            .ToArray();
        conn.UpdateSeenApps(Status(apps));

        conn.SeenAppCount.Should().Be(CastDeviceConnection.MaxSeenApps);
    }

    [Fact]
    public async Task Overlong_and_non_string_app_fields_are_ignored_without_throwing()
    {
        await using var conn = NewConnection();

        var grew = conn.UpdateSeenApps(Status(
            ("CC1AD845", new string('n', CastDeviceConnection.MaxAppNameLength + 1)),
            (42, "Numeric id"),
            ("233637DE", 7),
            ("233637DE", "YouTube")));

        grew.Should().BeTrue();
        conn.SeenAppCount.Should().Be(1);
    }

    [Fact]
    public async Task A_host_that_accepts_tcp_but_never_finishes_tls_is_given_up_on_and_retried()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepted = new List<TcpClient>();
        var acceptLoop = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var socket = await listener.AcceptTcpClientAsync();
                    lock (accepted) accepted.Add(socket);
                }
            }
            catch (Exception) { }
        });

        var client = new CastChannelClient("127.0.0.1", port, heartbeatSeconds: 5, NullLogger.Instance)
        {
            Authenticator = CastTestPki.Default.Authenticator(),
            ConnectTimeout = TimeSpan.FromMilliseconds(300),
        };
        await client.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (DateTimeOffset.UtcNow < deadline)
            {
                lock (accepted) if (accepted.Count >= 2) break;
                await Task.Delay(50);
            }

            lock (accepted) accepted.Count.Should().BeGreaterThanOrEqualTo(2,
                "a stalled TLS handshake must time out so the loop reconnects");
            client.IsConnected.Should().BeFalse();
        }
        finally
        {
            await client.DisposeAsync();
            listener.Stop();
            lock (accepted) foreach (var s in accepted) s.Dispose();
            await acceptLoop;
        }
    }
}
