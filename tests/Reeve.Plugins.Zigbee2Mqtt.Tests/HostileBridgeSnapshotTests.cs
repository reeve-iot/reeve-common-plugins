using System.Diagnostics;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Mqtt;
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
        host.TryGet<IMqttEgress>().Returns(new FakeMqttEgress(connection));
        var config = new Dictionary<string, string> { ["Host"] = "broker.example", ["TopicPrefix"] = "zigbee2mqtt" };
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

    [Fact]
    public async Task A_snapshot_refused_as_a_mass_removal_admits_no_new_device()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        const string known = """[{"ieee_address":"0x01","friendly_name":"a","type":"EndDevice","definition":{"model":"m","exposes":[]}},{"ieee_address":"0x02","friendly_name":"b","type":"EndDevice","definition":{"model":"m","exposes":[]}},{"ieee_address":"0x03","friendly_name":"c","type":"EndDevice","definition":{"model":"m","exposes":[]}}]""";
        var fakes = string.Join(",", Enumerable.Range(0, 50).Select(i =>
            "{\"ieee_address\":\"0xf" + i + "\",\"friendly_name\":\"fake" + i + "\",\"type\":\"EndDevice\",\"definition\":{\"model\":\"m\",\"exposes\":[]}}"));
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", known);
        events.ClearReceivedCalls();

        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", "[" + fakes + "]");

        await events.DidNotReceiveWithAnyArgs().DeviceDiscoveredAsync(default!, default);
        (await plugin.RedescribeDeviceAsync("0xf1", new RedescribeOptions(), default))
            .Should().BeOfType<RedescribeResult.Unreachable>();
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task A_snapshot_listing_more_devices_than_the_limit_is_ignored()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        var devices = string.Join(",", Enumerable.Range(0, Zigbee2MqttPlugin.MaxDevicesPerSnapshot + 1).Select(i =>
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
        var act = () => Zigbee2MqttPlugin.ValidateMqttTopicName(id);

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("0x00158d0001a2b3c4")]
    [InlineData("room/lamp")]
    public void A_plain_device_id_or_slash_name_is_accepted(string id) =>
        Zigbee2MqttPlugin.ValidateMqttTopicName(id).Should().Be(id);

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
