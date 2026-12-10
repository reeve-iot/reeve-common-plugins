using System.Diagnostics;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Shared.Mqtt;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class HostileBridgeSnapshotTests
{
    private const string Lamp = """{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}""";

    private static (Zigbee2MqttPlugin Plugin, FakeMqttConnection Connection, IDeviceEventSink Events) CreatePlugin()
    {
        var connection = new FakeMqttConnection();
        var events = Substitute.For<IDeviceEventSink>();
        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(events);
        host.Logger.Returns(NullLogger.Instance);
        host.TryGet<IPluginConnectionOwnership>().Returns(new FakeIngestOwnership());
        var config = new Dictionary<string, string> { ["Host"] = "broker.example", ["TopicPrefix"] = "zigbee2mqtt" };
        host.TryGet<IMqttBroker>().Returns(new FakeMqttBroker(connection));
        return (new Zigbee2MqttPlugin(Guid.NewGuid(), config, host), connection, events);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("""{"ieee_address":"0x02","friendly_name":"bad","type":"EndDevice","definition":"not an object"}""")]
    [InlineData("""{"ieee_address":"0x02","friendly_name":"bad","type":"EndDevice","definition":{"model":7,"exposes":[]}}""")]
    [InlineData("""{"ieee_address":"0x02","friendly_name":"bad","type":"EndDevice","definition":{"model":"m","exposes":[{"property":"state","access":"7"}]}}""")]
    [InlineData("""{"ieee_address":"0x02","friendly_name":"bad","type":"EndDevice","definition":{"model":"m","exposes":[{"property":"temperature","value_min":"low","value_max":[1],"value_step":{}}]}}""")]
    public async Task One_malformed_entry_does_not_stop_the_rest_of_the_snapshot(string badEntry)
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);

        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", "[" + badEntry + "," + Lamp + "]");

        await events.Received().DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(device => device.SourceId == "0x01"), Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    private static string Devices(IEnumerable<string> ids) =>
        "[" + string.Join(",", ids.Select(id =>
            "{\"ieee_address\":\"" + id + "\",\"friendly_name\":\"n" + id + "\",\"type\":\"EndDevice\",\"definition\":{\"model\":\"m\",\"exposes\":[]}}")) + "]";

    [Fact]
    public async Task Devices_introduced_while_a_mass_removal_is_refused_are_still_admitted()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);

        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", Devices(["0x01", "0x02", "0x03"]));
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", Devices(["0x03", "0x04"]));
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", Devices(["0x03", "0x04", "0x05"]));
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", Devices(["0x03", "0x04", "0x05", "0x06"]));

        foreach (var id in new[] { "0x04", "0x05", "0x06" })
        {
            await events.Received(1).DeviceDiscoveredAsync(
                Arg.Is<TypedDiscoveredDevice>(device => device.SourceId == id), Arg.Any<CancellationToken>());
            (await plugin.RedescribeDeviceAsync(id, new RedescribeOptions(), default))
                .Should().BeOfType<RedescribeResult.Described>();
        }
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task Refused_snapshots_cannot_grow_the_devices_past_the_instance_limit()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices",
            Devices(Enumerable.Range(0, Zigbee2MqttDeviceInventory.MaxKnownDevices).Select(i => $"0x{i:x}")));
        events.ClearReceivedCalls();

        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", Devices(Enumerable.Range(0, 50).Select(i => $"0xf{i:x}0000")));

        await events.DidNotReceiveWithAnyArgs().DeviceDiscoveredAsync(default!, default);
        (await plugin.RedescribeDeviceAsync("0xf10000", new RedescribeOptions(), default))
            .Should().BeOfType<RedescribeResult.Unreachable>();
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task A_snapshot_listing_more_devices_than_the_limit_is_ignored()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        var devices = string.Join(",", Enumerable.Range(0, Zigbee2MqttDeviceInventory.MaxDevicesPerSnapshot + 1).Select(i =>
            "{\"ieee_address\":\"0x" + i.ToString("x") + "\",\"friendly_name\":\"d" + i + "\",\"type\":\"EndDevice\"}"));

        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", "[" + devices + "]");

        await events.DidNotReceiveWithAnyArgs().DeviceDiscoveredAsync(default!, default);
        await plugin.DisposeAsync();
    }

    [Fact]
    public void Many_exposes_are_classified_in_linear_time_and_capped()
    {
        var exposes = string.Join(",", Enumerable.Repeat("""{"property":"local_temperature"}""", 60_000));
        using var document = JsonDocument.Parse(
            """{"ieee_address":"0x01","friendly_name":"t","type":"EndDevice","definition":{"model":"m","exposes":[""" + exposes + "]}}");
        var stopwatch = Stopwatch.StartNew();

        var device = Zigbee2MqttPlugin.ParseTypedDiscoveredDevice(document.RootElement);

        device.Should().NotBeNull();
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData("front+door")]
    [InlineData("front#")]
    [InlineData("a\0b")]
    [InlineData("/lamp")]
    [InlineData("lamp/")]
    [InlineData("room//lamp")]
    public void A_device_id_that_cannot_be_an_mqtt_topic_level_is_refused(string id)
    {
        var act = () => Zigbee2MqttBrokerLink.ValidateMqttTopicName(id);

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("0x00158d0001a2b3c4")]
    [InlineData("room/lamp")]
    public void A_plain_device_id_or_slash_name_is_accepted(string id) =>
        Zigbee2MqttBrokerLink.ValidateMqttTopicName(id).Should().Be(id);

    [Fact]
    public async Task A_command_to_a_wildcard_device_id_publishes_nothing()
    {
        var (plugin, connection, _) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);

        var act = () => plugin.SendDeviceCommandAsync("lamp/#", "set", """{"state":"ON"}""", default);

        await act.Should().ThrowAsync<ArgumentException>();
        connection.Published.Should().NotContain(message => message.Topic.EndsWith("/set", StringComparison.Ordinal));
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task A_bridge_event_or_action_of_the_wrong_json_type_is_ignored()
    {
        var (plugin, connection, _) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);

        var bridgeEvent = () => connection.DeliverAsync("zigbee2mqtt/bridge/event", """{"type":1,"data":{}}""");

        await bridgeEvent.Should().NotThrowAsync();
        await plugin.DisposeAsync();
    }
}
