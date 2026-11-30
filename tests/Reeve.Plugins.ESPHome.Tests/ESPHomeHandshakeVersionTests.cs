#pragma warning disable CS0612
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ESPHomeHandshakeVersionTests
{
    private const string Node = "esphome-proxy";

    private static ESPHomePlugin NewPlugin(out IPluginHostServices host)
    {
        host = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(host);
        host.Logger.Returns(NullLogger.Instance);
        return new ESPHomePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["MdnsEnabled"] = "false" }, host);
    }

    [Fact]
    public async Task ApiVersion115Proxy_FinishesTheHandshake_WithoutEverSeeingAConnectResponse()
    {
        await using var server = new MockESPHomeServer(bluetoothProxy: true, apiVersionMinor: 15);
        server.Start();
        var plugin = NewPlugin(out var host);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        server.ReceivedMessages.OfType<DeviceInfoRequest>().Should().NotBeEmpty(
            "the handshake must not stall waiting for a ConnectResponse the firmware no longer sends");
        server.ReceivedMessages.OfType<ListEntitiesRequest>().Should().NotBeEmpty();
        server.ReceivedMessages.OfType<SubscribeBluetoothLEAdvertisementsRequest>().Should().NotBeEmpty(
            "a BLE proxy that never subscribes relays no advertisements, which is how the sensors went stale");

        await host.DeviceEvents.Received().DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d.SourceId == Node + "/#switches" && d is DiscoveredSwitchDevice),
            Arg.Any<CancellationToken>());

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task ApiVersion115Device_DoesNotSendTheAuthenticationRequest()
    {
        await using var server = new MockESPHomeServer(apiVersionMinor: 15);
        server.Start();
        var plugin = NewPlugin(out _);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        server.ReceivedMessages.OfType<AuthenticationRequest>().Should().BeEmpty(
            "API 1.15 dropped the message; sending it just leaves an unanswered request on the wire");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task ApiVersion114Device_StillAuthenticatesBeforeAskingForDeviceInfo()
    {
        await using var server = new MockESPHomeServer(apiVersionMinor: 14);
        server.Start();
        var plugin = NewPlugin(out _);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, "hunter2");
        await TestWaits.WaitForHandshakeAsync(server);

        var sent = server.ReceivedMessages.OfType<AuthenticationRequest>().ToList();
        sent.Should().ContainSingle();
        sent[0].Password.Should().Be("hunter2");
        server.ReceivedMessages.OfType<DeviceInfoRequest>().Should().NotBeEmpty();

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task Handshake_ThatNeverCompletes_DropsTheSocketAndReconnects()
    {
        await using var server = new MockESPHomeServer(stallAfterHello: true);
        server.Start();
        var plugin = NewPlugin(out _);
        plugin.HandshakeTimeout = TimeSpan.FromSeconds(1);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitUntilAsync(
            () => server.ReceivedMessages.OfType<HelloRequest>().Count() > 1,
            "the stalled socket to be dropped and the handshake retried",
            TimeSpan.FromSeconds(30));

        server.ReceivedMessages.OfType<HelloRequest>().Should().HaveCountGreaterThan(1,
            "a socket that answers pings but never lists entities must be retried, not held open for days");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task Health_ForAConnectionThatNeverListedEntities_IsNotHealthy()
    {
        await using var server = new MockESPHomeServer(stallAfterHello: true);
        server.Start();
        var plugin = NewPlugin(out _);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitUntilAsync(
            () => server.ReceivedMessages.OfType<DeviceInfoRequest>().Any(),
            "the socket to connect and then stall part-way through the handshake");

        plugin.GetHealth().Status.Should().NotBe(PluginHealthStatus.Healthy,
            "an open socket that relays nothing is what let the node stay dead unnoticed");

        await plugin.StopAsync(default);
    }
}
