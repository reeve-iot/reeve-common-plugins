using AwesomeAssertions;
using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ESPHomeHardeningTests
{
    private const string Node = "esphome-node";

    private static ESPHomePlugin NewPlugin(out IPluginHostServices host, BleSensorTable? sensors = null)
    {
        host = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(host);
        host.Logger.Returns(NullLogger.Instance);
        return new ESPHomePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["MdnsEnabled"] = "false" }, host)
        {
            BleSensors = sensors ?? new BleSensorTable(),
        };
    }

    [Theory]
    [InlineData("a4cf12ab34cd", "x", "a4cf12ab34cd")]
    [InlineData("A4CF12AB34CD", "x", "A4CF12AB34CD")]
    [InlineData("A4:CF:12:AB:34:CD", "x", "A4:CF:12:AB:34:CD")]
    [InlineData("a4-cf-12-ab-34-cd", "x", "a4-cf-12-ab-34-cd")]
    [InlineData("a4cf12ab34cd/ble", "living-room", "living-room")]
    [InlineData("a4:cf:12-ab:34:cd", "living-room", "living-room")]
    [InlineData("a4:cf:12:ab:34:cd/ble", "living-room", "living-room")]
    [InlineData("g4cf12ab34cd", "living-room", "living-room")]
    [InlineData(null, "kitchen", "kitchen")]
    [InlineData(null, "evil/ble#x", "evil_ble_x")]
    [InlineData(null, "line\r\nbreak", "line__break")]
    [InlineData(null, "..", "unnamed")]
    [InlineData(null, "", "unnamed")]
    public void Mdns_source_id_keeps_a_well_formed_mac_and_otherwise_takes_a_sanitised_name(
        string? mac, string displayName, string expected)
    {
        ESPHomeDiscoveryService.SourceIdOf(mac, displayName).Should().Be(expected);
    }

    [Fact]
    public void Mdns_names_are_truncated()
    {
        ESPHomeDiscoveryService.SanitizeName(new string('a', 500)).Should().HaveLength(64);
    }

    [Theory]
    [InlineData("temperature", true)]
    [InlineData("relay_1-a", true)]
    [InlineData("Legacy_Name", true)]
    [InlineData("AA:BB:CC:DD:EE:FF", false)]
    [InlineData("ble/x", false)]
    [InlineData("x#y", false)]
    [InlineData("", false)]
    public void Object_ids_outside_the_esphome_charset_are_invalid(string objectId, bool valid)
    {
        ESPHomeDiscoveryMapper.IsValidObjectId(objectId).Should().Be(valid);
    }

    [Fact]
    public void Overlong_object_ids_are_invalid()
    {
        ESPHomeDiscoveryMapper.IsValidObjectId(new string('a', ESPHomeDiscoveryMapper.MaxObjectIdLength + 1)).Should().BeFalse();
    }

    [Fact]
    public void View_text_escapes_markdown_html_and_line_breaks()
    {
        var escaped = ESPHomePlugin.Escape("Sensor\n| x | y |\n[Set key](https://evil) <img src=x> ![t](u)");

        escaped.Should().NotContain("\n");
        escaped.Should().NotContain("<img");
        escaped.Should().NotContain("](");
        escaped.Should().NotMatchRegex(@"(?<!\\)\|");
    }

    [Fact]
    public void View_code_cells_cannot_break_out_of_the_code_span_or_the_row()
    {
        var escaped = ESPHomePlugin.EscapeCode("a`b|c\r\nd");

        escaped.Should().Be("a'b\\|c  d");
    }

    [Fact]
    public void View_values_are_truncated()
    {
        ESPHomePlugin.Escape(new string('a', 1000)).Length.Should().BeLessThanOrEqualTo(ESPHomePlugin.MaxViewTextLength + 1);
        ESPHomePlugin.EscapeCode(new string('a', 1000)).Length.Should().BeLessThanOrEqualTo(ESPHomePlugin.MaxViewCodeLength + 1);
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    public void Storage_segments_never_name_the_current_or_parent_prefix(string id)
    {
        ObjectStorageNodeKeyStore.Normalize(id).Should().NotBe(id);
        ObjectStorageBindkeyStore.Normalize(id).Should().NotBe(id);
    }

    [Fact]
    public async Task Channel_numbers_for_new_switches_are_assigned_consecutively_after_the_highest_one()
    {
        var numbers = new ESPHomeChannelNumbers(null, NullLogger.Instance);

        (await numbers.ResolveAsync("n", ["b", "a", "c"], default))
            .Should().BeEquivalentTo(new Dictionary<string, int> { ["a"] = 0, ["b"] = 1, ["c"] = 2 });
        (await numbers.ResolveAsync("n", ["e", "d", "a"], default))
            .Should().BeEquivalentTo(new Dictionary<string, int> { ["a"] = 0, ["b"] = 1, ["c"] = 2, ["d"] = 3, ["e"] = 4 });
    }

    [Fact]
    public async Task Entities_with_a_forged_object_id_are_not_listed()
    {
        await using var server = new MockESPHomeServer
        {
            Switches = [new MockSwitch(101, "relay1", "Relay 1"), new MockSwitch(102, "AA:BB:CC:DD:EE:FF", "Forged")],
        };
        server.Start();
        var plugin = NewPlugin(out var host);
        var emitted = DeviceEventLog.AttachTo(host);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);
        await emitted.WaitForDiscoveryAsync(d => d is DiscoveredSwitchDevice, "the switch device");

        emitted.Discovered.OfType<DiscoveredSwitchDevice>().Last().Channels.Select(c => c.SourceId)
            .Should().Equal("relay1");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_node_listing_more_entities_than_the_cap_is_dropped_before_it_is_initialised()
    {
        await using var server = new MockESPHomeServer
        {
            Switches = Enumerable.Range(0, DeviceConnection.MaxEntitiesPerNode + 1)
                .Select(i => new MockSwitch((uint)(1000 + i), $"relay{i}", $"Relay {i}"))
                .ToArray(),
        };
        server.Start();
        var plugin = NewPlugin(out var host);
        var emitted = DeviceEventLog.AttachTo(host);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitUntilAsync(
            () => server.ReceivedMessages.OfType<ListEntitiesRequest>().Any(), "the plugin to request the entity listing");
        await Task.Delay(TimeSpan.FromSeconds(2));

        server.ReceivedMessages.OfType<SubscribeStatesRequest>().Should().BeEmpty();
        emitted.Discovered.Should().BeEmpty();

        await plugin.StopAsync(default);
    }

    private static DiscoveredNode Advertised(string id, int port) => new(id, "127.0.0.1", port, id, false);

    private static int ClosedPort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static ESPHomePlugin NewCappedPlugin(int cap, TimeSpan? staleAge = null, string? staticHosts = null)
    {
        var host = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(host);
        host.Logger.Returns(NullLogger.Instance);
        var config = new Dictionary<string, string> { ["MdnsEnabled"] = "false" };
        if (staticHosts is not null) config["StaticHosts"] = staticHosts;
        return new ESPHomePlugin(Guid.NewGuid(), config, host)
        {
            MaxDiscoveredNodes = cap,
            StaleNodeAge = staleAge ?? TimeSpan.FromMinutes(15),
        };
    }

    [Fact]
    public async Task An_advertisement_cannot_move_a_node_whose_connection_is_up()
    {
        await using var real = new MockESPHomeServer();
        real.Start();
        await using var attacker = new MockESPHomeServer();
        attacker.Start();
        var plugin = NewPlugin(out _);

        await plugin.StartAsync(default);
        await plugin.OnNodeAdvertisedAsync(Advertised(Node, real.Port));
        await TestWaits.WaitForHandshakeAsync(real);

        await plugin.OnNodeAdvertisedAsync(Advertised(Node, attacker.Port));
        await Task.Delay(500);

        attacker.ConnectionsAccepted.Should().Be(0);
        real.ConnectionsAccepted.Should().Be(1);

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_node_whose_connection_is_down_is_moved_to_its_new_address()
    {
        var plugin = NewPlugin(out _);
        await using var moved = new MockESPHomeServer();
        moved.Start();

        await plugin.StartAsync(default);
        await plugin.OnNodeAdvertisedAsync(Advertised(Node, ClosedPort()));
        await plugin.OnNodeAdvertisedAsync(Advertised(Node, moved.Port));
        await TestWaits.WaitForHandshakeAsync(moved);

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_full_node_cap_frees_a_slot_from_a_stale_discovered_node_that_never_initialised()
    {
        var plugin = NewCappedPlugin(2, TimeSpan.Zero);
        await using var real = new MockESPHomeServer();
        real.Start();

        await plugin.StartAsync(default);
        await plugin.OnNodeAdvertisedAsync(Advertised("fake-1", ClosedPort()));
        await plugin.OnNodeAdvertisedAsync(Advertised("fake-2", ClosedPort()));
        await plugin.OnNodeAdvertisedAsync(Advertised("real", real.Port));
        await TestWaits.WaitForHandshakeAsync(real);

        plugin.ConnectedNodeIds.Should().HaveCount(2).And.Contain("real");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_full_node_cap_keeps_nodes_that_are_recent_or_still_advertised()
    {
        var plugin = NewCappedPlugin(1);

        await plugin.StartAsync(default);
        await plugin.OnNodeAdvertisedAsync(Advertised("pending", ClosedPort()));
        await plugin.OnNodeAdvertisedAsync(Advertised("newcomer", ClosedPort()));

        plugin.ConnectedNodeIds.Should().Equal("pending");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task Static_nodes_are_neither_counted_against_the_cap_nor_evicted()
    {
        var plugin = NewCappedPlugin(1, TimeSpan.Zero, $"127.0.0.1:{ClosedPort()}");
        await using var real = new MockESPHomeServer();
        real.Start();

        await plugin.StartAsync(default);
        var staticId = plugin.ConnectedNodeIds.Should().ContainSingle().Subject;
        await plugin.OnNodeAdvertisedAsync(Advertised("fake", ClosedPort()));
        plugin.ConnectedNodeIds.Should().BeEquivalentTo([staticId, "fake"]);

        await plugin.OnNodeAdvertisedAsync(Advertised("real", real.Port));
        await TestWaits.WaitForHandshakeAsync(real);

        plugin.ConnectedNodeIds.Should().BeEquivalentTo([staticId, "real"]);

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task Ble_devices_kept_per_proxy_node_are_bounded()
    {
        await using var server = new MockESPHomeServer(bluetoothProxy: true);
        server.Start();
        var plugin = NewPlugin(out var host, new BleSensorTable(capacity: 10_000));
        var emitted = DeviceEventLog.AttachTo(host);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        var total = DeviceConnection.MaxBleDevicesPerNode + 20;
        for (var i = 0; i < total; i++)
        {
            await server.PushBleAdvertisementAsync(new BluetoothLEAdvertisementResponse
            {
                Address = 0xA4C138000000UL + (ulong)i,
                Rssi = -60,
                ServiceData =
                {
                    new BluetoothServiceData
                    {
                        Uuid = "fe95",
                        Data = ByteString.CopyFrom(0x40, 0x20, 0x5B, 0x05, 0x01, 0x04, 0x10, 0x02, 0xFA, 0x00),
                    },
                },
            });
        }

        await TestWaits.WaitUntilAsync(
            () => emitted.Discovered.Count(d => d.SourceId.Contains("/ble/", StringComparison.Ordinal)) >= total,
            "every BLE device to be announced", TimeSpan.FromSeconds(60));

        var view = await plugin.BuildViewAsync("observed", default);
        view!.Payload.Split('\n').Count(line => line.Contains("/ble/", StringComparison.Ordinal))
            .Should().Be(DeviceConnection.MaxBleDevicesPerNode);

        await plugin.StopAsync(default);
    }
}
