using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Shared.Mqtt;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class BrokerOutageTests : IAsyncDisposable
{
    private const string Devices = """
        [{"ieee_address":"0x01","friendly_name":"lamp","type":"Router","definition":{"model":"one","exposes":[]}},
         {"ieee_address":"0x02","friendly_name":"plug","type":"Router","definition":{"model":"two","exposes":[]}}]
        """;

    private readonly FakeMqttConnection connection = new();
    private readonly List<(string SourceId, bool Online)> reports = [];
    private readonly FakeMqttBroker broker;
    private readonly Zigbee2MqttPlugin plugin;

    public BrokerOutageTests()
    {
        broker = new FakeMqttBroker(connection);
        var events = Substitute.For<IDeviceEventSink>();
        events.When(sink => sink.DeviceAvailabilityChangedAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()))
            .Do(call => reports.Add(((string)call[0], (bool)call[1])));
        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(events);
        host.Logger.Returns(NullLogger.Instance);
        host.TryGet<IPluginConnectionOwnership>().Returns(new FakeIngestOwnership());
        host.TryGet<IMqttBroker>().Returns(broker);
        plugin = new Zigbee2MqttPlugin(Guid.NewGuid(), new Dictionary<string, string> { ["Host"] = "broker.example" }, host);
    }

    public ValueTask DisposeAsync() => plugin.DisposeAsync();

    [Fact]
    public async Task Every_device_goes_offline_with_the_broker_and_returns_with_it()
    {
        await StartAsync();

        await LoseLinkAsync();
        reports.Should().BeEquivalentTo([("0x01", false), ("0x02", false)]);

        reports.Clear();
        await RestoreLinkAsync();
        reports.Should().BeEquivalentTo([("0x01", true), ("0x02", true)]);
    }

    [Fact]
    public async Task A_device_that_was_offline_before_the_outage_stays_offline_after_it()
    {
        await StartAsync();
        await connection.DeliverAsync("zigbee2mqtt/plug/availability", """{"state":"offline"}""", retain: true);
        await LoseLinkAsync();
        reports.Clear();

        await RestoreLinkAsync();

        reports.Should().Equal(("0x01", true));
    }

    [Fact]
    public async Task A_cleared_availability_topic_no_longer_holds_the_device_offline()
    {
        await StartAsync();
        await connection.DeliverAsync("zigbee2mqtt/plug/availability", "offline", retain: true);
        await connection.DeliverAsync("zigbee2mqtt/plug/availability", "");
        await LoseLinkAsync();
        reports.Clear();

        await RestoreLinkAsync();

        reports.Should().BeEquivalentTo([("0x01", true), ("0x02", true)]);
    }

    [Fact]
    public async Task An_offline_report_that_arrives_before_the_device_list_still_holds_after_it()
    {
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/plug/availability", "offline", retain: true);
        reports.Clear();

        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", Devices, retain: true);

        reports.Should().Equal(("0x02", false));
    }

    [Fact]
    public async Task A_replayed_state_does_not_bring_an_offline_device_back()
    {
        await StartAsync();
        await connection.DeliverAsync("zigbee2mqtt/plug/availability", "offline", retain: true);
        reports.Clear();

        await connection.DeliverAsync("zigbee2mqtt/plug", """{"linkquality":90}""", retain: true);

        reports.Should().Equal(("0x02", false));
    }

    [Fact]
    public async Task A_device_is_not_described_again_while_the_broker_is_gone()
    {
        await StartAsync();
        await LoseLinkAsync();

        (await plugin.RedescribeDeviceAsync("0x01", new RedescribeOptions(), default)).Should().BeOfType<RedescribeResult.Unreachable>();

        await RestoreLinkAsync();
        (await plugin.RedescribeDeviceAsync("0x01", new RedescribeOptions(), default)).Should().BeOfType<RedescribeResult.Described>();
    }

    [Fact]
    public async Task Stopping_the_plugin_reports_no_device_offline()
    {
        await StartAsync();

        await plugin.StopAsync(CancellationToken.None);

        reports.Should().BeEmpty();
    }

    [Fact]
    public async Task Every_device_goes_offline_with_the_bridge_and_returns_with_it()
    {
        await StartAsync();
        await connection.DeliverAsync("zigbee2mqtt/plug/availability", "offline", retain: true);
        reports.Clear();

        await SetBridgeAsync("offline");
        reports.Should().BeEquivalentTo([("0x01", false), ("0x02", false)]);

        reports.Clear();
        await SetBridgeAsync("online");
        reports.Should().Equal(("0x01", true));
    }

    [Fact]
    public async Task The_broker_does_not_bring_the_devices_of_an_offline_bridge_back()
    {
        await StartAsync();
        await SetBridgeAsync("offline");
        await LoseLinkAsync();
        reports.Clear();

        await RestoreLinkAsync();
        reports.Should().BeEmpty();

        await SetBridgeAsync("online");
        reports.Should().BeEquivalentTo([("0x01", true), ("0x02", true)]);
    }

    [Fact]
    public async Task What_the_broker_replays_does_not_bring_the_devices_of_an_offline_bridge_back()
    {
        await plugin.StartAsync(CancellationToken.None);
        await SetBridgeAsync("offline");

        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", Devices, retain: true);
        await connection.DeliverAsync("zigbee2mqtt/lamp/availability", "online", retain: true);
        await connection.DeliverAsync("zigbee2mqtt/lamp", """{"linkquality":90}""", retain: true);

        reports.Should().NotBeEmpty().And.OnlyContain(report => !report.Online);
    }

    [Fact]
    public async Task A_live_message_is_believed_over_an_offline_bridge()
    {
        await StartAsync();
        await SetBridgeAsync("offline");
        reports.Clear();

        await connection.DeliverAsync("zigbee2mqtt/lamp", """{"linkquality":90}""");
        await connection.DeliverAsync("zigbee2mqtt/lamp/availability", "online");

        reports.Should().Equal(("0x01", true));
    }

    [Fact]
    public async Task A_device_is_not_described_again_while_the_bridge_is_offline()
    {
        await StartAsync();
        await SetBridgeAsync("offline");

        (await plugin.RedescribeDeviceAsync("0x01", new RedescribeOptions(), default)).Should().BeOfType<RedescribeResult.Unreachable>();

        await SetBridgeAsync("online");
        (await plugin.RedescribeDeviceAsync("0x01", new RedescribeOptions(), default)).Should().BeOfType<RedescribeResult.Described>();
    }

    private Task SetBridgeAsync(string state) =>
        connection.DeliverAsync("zigbee2mqtt/bridge/state", $$"""{"state":"{{state}}"}""", retain: true);

    private async Task StartAsync()
    {
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", Devices, retain: true);
    }

    private Task LoseLinkAsync() => broker.Options.Single().LinkLost!(CancellationToken.None);

    private Task RestoreLinkAsync() => broker.Options.Single().LinkRestored!(CancellationToken.None);
}
