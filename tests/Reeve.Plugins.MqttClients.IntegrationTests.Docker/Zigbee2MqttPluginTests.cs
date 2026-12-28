extern alias Z2mPlugin;

using System.Globalization;
using AwesomeAssertions;
using MQTTnet;
using MQTTnet.Protocol;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.TestKit;
using Xunit;
using Z2mPlugin::Reeve.Plugins.Zigbee2Mqtt;
using static Reeve.Plugins.MqttClients.IntegrationTests.BrokerTraffic;

namespace Reeve.Plugins.MqttClients.IntegrationTests;

[Collection(MosquittoCollection.Name)]
public sealed class Zigbee2MqttPluginTests(MosquittoFixture broker)
{
    private readonly string prefix = $"zigbee2mqtt-{Guid.NewGuid():N}";

    [Fact]
    public async Task The_device_list_of_the_bridge_is_discovered_as_a_light_a_switch_and_a_sensor()
    {
        broker.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        using var bridge = await broker.ObserverAsync($"bridge-{Guid.NewGuid():N}", ct);
        using var host = HostWithLease();
        await using var plugin = Plugin(host);
        await plugin.StartAsync(ct);

        await PublishAsync(bridge, $"{prefix}/bridge/devices", """
            [
              {"ieee_address":"0x01","friendly_name":"lamp","type":"Router","definition":{"model":"Light","exposes":[
                {"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"},
                {"type":"numeric","name":"brightness","property":"brightness","access":7,"value_min":0,"value_max":254}]}},
              {"ieee_address":"0x02","friendly_name":"hallway","type":"Router","definition":{"model":"Switch","exposes":[
                {"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}},
              {"ieee_address":"0x03","friendly_name":"bedroom","type":"EndDevice","definition":{"model":"Sensor","exposes":[
                {"type":"numeric","name":"temperature","property":"temperature","access":1,"unit":"°C"},
                {"type":"numeric","name":"humidity","property":"humidity","access":1,"unit":"%"}]}}
            ]
            """, retain: true, ct);

        await Eventually(() => host.DeviceEventSink.Discovered.Count >= 3, ct);
        host.DeviceEventSink.Discovered.Select(device => (device.SourceId, device.GetType())).Should().BeEquivalentTo(
        [
            ("0x01", typeof(DiscoveredLightDevice)),
            ("0x02", typeof(DiscoveredSwitchDevice)),
            ("0x03", typeof(DiscoveredSensorDevice)),
        ]);
    }

    [Theory]
    [InlineData("online", true)]
    [InlineData("offline", false)]
    [InlineData("""{"state":"online"}""", true)]
    [InlineData("""{"state":"offline"}""", false)]
    public async Task An_availability_message_reports_the_device_online_or_offline(string payload, bool online)
    {
        broker.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        using var bridge = await broker.ObserverAsync($"bridge-{Guid.NewGuid():N}", ct);
        using var host = HostWithLease();
        await using var plugin = Plugin(host);
        await plugin.StartAsync(ct);

        await PublishAsync(bridge, $"{prefix}/lamp/availability", payload, retain: true, ct);

        await Eventually(() => host.DeviceEventSink.AvailabilityChanges.Count > 0, ct);
        var change = host.DeviceEventSink.AvailabilityChanges.Should().ContainSingle().Subject;
        change.DeviceSourceId.Should().Be("lamp");
        change.Online.Should().Be(online);
    }

    [Fact]
    public async Task A_state_message_reaches_the_host_unchanged()
    {
        broker.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        const string payload = """{"state":"ON","brightness":200}""";
        using var bridge = await broker.ObserverAsync($"bridge-{Guid.NewGuid():N}", ct);
        using var host = HostWithLease();
        await using var plugin = Plugin(host);
        await plugin.StartAsync(ct);

        await PublishAsync(bridge, $"{prefix}/lamp", payload, retain: true, ct);

        await Eventually(() => host.DeviceEventSink.StateChanges.Count > 0, ct);
        var change = host.DeviceEventSink.StateChanges.Should().ContainSingle().Subject;
        change.DeviceSourceId.Should().Be("lamp");
        change.StateJson.Should().Be(payload);
    }

    [Fact]
    public async Task A_command_arrives_on_the_set_topic_of_the_device()
    {
        broker.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        const string payload = """{"state":"ON","brightness":128}""";
        using var bridge = await broker.ObserverAsync($"bridge-{Guid.NewGuid():N}", ct);
        var heard = Listen(bridge);
        await bridge.SubscribeAsync($"{prefix}/+/set", MqttQualityOfServiceLevel.AtLeastOnce, ct);
        using var host = HostWithLease();
        await using var plugin = Plugin(host);
        await plugin.StartAsync(ct);
        await Eventually(() => plugin.GetHealth().Status == PluginHealthStatus.Healthy, ct);

        await plugin.SendDeviceCommandAsync("lamp", "state", payload, ct);

        await Eventually(() => !heard.IsEmpty, ct);
        heard.Should().Equal(($"{prefix}/lamp/set", payload));
    }

    [Fact]
    public async Task Devices_are_offline_while_the_broker_is_stopped_and_return_with_it()
    {
        broker.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        await using var stoppable = await MosquittoFixture.StartStoppableAsync(ct);
        var port = stoppable.GetMappedPublicPort(1883);
        using var bridge = await MosquittoFixture.ObserverAsync(stoppable.Hostname, port, $"bridge-{Guid.NewGuid():N}", ct);
        using var host = HostWithLease();
        await using var plugin = Plugin(host, stoppable.Hostname, port, "", "");
        await plugin.StartAsync(ct);
        await PublishAsync(bridge, $"{prefix}/bridge/devices",
            """[{"ieee_address":"0x01","friendly_name":"lamp","type":"Router","definition":{"model":"Light","exposes":[]}}]""", retain: true, ct);
        await Eventually(() => host.DeviceEventSink.Discovered.Count > 0, ct);

        await MosquittoFixture.StopBrokerAsync(stoppable, ct);
        await Eventually(() => host.DeviceEventSink.AvailabilityChanges.Count == 1, ct);
        await MosquittoFixture.StartBrokerAgainAsync(stoppable, ct);
        await Eventually(() => host.DeviceEventSink.AvailabilityChanges.Count == 2, ct);

        host.DeviceEventSink.AvailabilityChanges.Select(change => (change.DeviceSourceId, change.Online))
            .Should().Equal(("0x01", false), ("0x01", true));
    }

    [Fact]
    public async Task Devices_are_offline_after_the_bridge_dies_and_return_when_it_starts_again()
    {
        broker.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        using var host = HostWithLease();
        await using var plugin = Plugin(host);
        await plugin.StartAsync(ct);
        using (var bridge = new MqttClientFactory().CreateMqttClient())
        {
            await bridge.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(broker.Host, broker.Port)
                .WithWillTopic($"{prefix}/bridge/state")
                .WithWillPayload("""{"state":"offline"}""")
                .WithWillRetain()
                .Build(), ct);
            await PublishAsync(bridge, $"{prefix}/bridge/state", """{"state":"online"}""", retain: true, ct);
            await PublishAsync(bridge, $"{prefix}/bridge/devices",
                """[{"ieee_address":"0x01","friendly_name":"lamp","type":"Router","definition":{"model":"Light","exposes":[]}}]""", retain: true, ct);
            await Eventually(() => host.DeviceEventSink.Discovered.Count > 0, ct);
        }

        await Eventually(() => host.DeviceEventSink.AvailabilityChanges.Count == 1, ct);
        using var restarted = await broker.ObserverAsync($"bridge-{Guid.NewGuid():N}", ct);
        await PublishAsync(restarted, $"{prefix}/bridge/state", """{"state":"online"}""", retain: true, ct);
        await Eventually(() => host.DeviceEventSink.AvailabilityChanges.Count == 2, ct);

        host.DeviceEventSink.AvailabilityChanges.Select(change => (change.DeviceSourceId, change.Online))
            .Should().Equal(("0x01", false), ("0x01", true));
    }

    [Fact]
    public async Task The_health_follows_the_state_of_the_bridge()
    {
        broker.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        using var bridge = await broker.ObserverAsync($"bridge-{Guid.NewGuid():N}", ct);
        using var host = HostWithLease();
        await using var plugin = Plugin(host);
        await plugin.StartAsync(ct);

        await PublishAsync(bridge, $"{prefix}/bridge/state", "offline", retain: true, ct);
        await Eventually(() => plugin.GetHealth().Status == PluginHealthStatus.Unhealthy, ct);

        await PublishAsync(bridge, $"{prefix}/bridge/state", "online", retain: true, ct);
        await Eventually(() => plugin.GetHealth().Status == PluginHealthStatus.Healthy, ct);
    }

    [Fact]
    public async Task The_right_password_connects_to_a_broker_that_demands_a_login()
    {
        broker.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        await using var guarded = await MosquittoFixture.StartWithLoginAsync("reeve", "right", ct);
        using var host = HostWithLease();
        await using var plugin = Plugin(host, guarded.Hostname, guarded.GetMappedPublicPort(1883), "reeve", "right");

        await plugin.StartAsync(ct);

        await Eventually(() => plugin.GetHealth().Status == PluginHealthStatus.Healthy, ct);
    }

    [Theory]
    [InlineData("reeve", "wrong")]
    [InlineData("", "")]
    public async Task A_login_the_broker_refuses_is_named_in_the_health(string username, string password)
    {
        broker.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        await using var guarded = await MosquittoFixture.StartWithLoginAsync("reeve", "right", ct);
        using var host = HostWithLease();
        await using var plugin = Plugin(host, guarded.Hostname, guarded.GetMappedPublicPort(1883), username, password);

        await plugin.StartAsync(ct);

        await Eventually(() => plugin.GetHealth().Message?.Contains("refuses the login", StringComparison.Ordinal) is true, ct);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
    }

    [Theory]
    [InlineData("3,4", false, null)]
    [InlineData("3,4", true, "does not accept MQTT 5. Turn \"Use MQTT 5\" off.")]
    [InlineData("5", true, null)]
    [InlineData("5", false, "does not accept MQTT 3.1.1. Turn \"Use MQTT 5\" on.")]
    public async Task A_broker_limited_to_one_version_connects_or_the_health_names_the_setting(string accepted, bool useMqtt5, string? advice)
    {
        broker.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        await using var limited = await MosquittoFixture.StartWithAsync($"accept_protocol_versions {accepted}", "topic readwrite #", ct);
        using var host = HostWithLease();
        await using var plugin = Plugin(host, limited.Hostname, limited.GetMappedPublicPort(1883), "", "", useMqtt5);

        await plugin.StartAsync(ct);

        await Eventually(() => advice is null
            ? plugin.GetHealth().Status == PluginHealthStatus.Healthy
            : plugin.GetHealth().Message?.Contains(advice, StringComparison.Ordinal) is true, ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_broker_from_before_mqtt_5_connects_or_the_health_names_the_setting(bool useMqtt5)
    {
        broker.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        await using var old = await MosquittoFixture.StartFromBeforeMqtt5Async(ct);
        using var host = HostWithLease();
        await using var plugin = Plugin(host, old.Hostname, old.GetMappedPublicPort(1883), "", "", useMqtt5);

        await plugin.StartAsync(ct);

        await Eventually(() => useMqtt5
            ? plugin.GetHealth().Message?.Contains("Turn \"Use MQTT 5\" off", StringComparison.Ordinal) is true
            : plugin.GetHealth().Status == PluginHealthStatus.Healthy, ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Subscriptions_the_broker_refuses_are_named_in_the_health(bool useMqtt5)
    {
        broker.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        await using var refusing = await MosquittoFixture.StartRefusingSubscriptionsAsync("reeve", "right-password", ct);
        using var host = HostWithLease();
        await using var plugin = Plugin(host, refusing.Hostname, refusing.GetMappedPublicPort(1883), "reeve", "right-password", useMqtt5);

        await plugin.StartAsync(ct);

        await Eventually(() => plugin.GetHealth().Message?.Contains("but the broker refuses", StringComparison.Ordinal) is true, ct);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
    }

    [Fact]
    public async Task A_command_the_broker_does_not_allow_fails_with_mqtt_5()
    {
        broker.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        await using var readOnly = await MosquittoFixture.StartWithAsync("", "topic read #", ct);
        using var host = HostWithLease();
        await using var plugin = Plugin(host, readOnly.Hostname, readOnly.GetMappedPublicPort(1883), "", "", useMqtt5: true);
        await plugin.StartAsync(ct);
        await Eventually(() => plugin.GetHealth().Status == PluginHealthStatus.Healthy, ct);

        var command = () => plugin.SendDeviceCommandAsync("lamp", "state", """{"state":"ON"}""", ct);

        (await command.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*does not allow this message*");
    }

    private Zigbee2MqttPlugin Plugin(FakePluginHostServices host) => Plugin(host, broker.Host, broker.Port, "", "");

    private Zigbee2MqttPlugin Plugin(FakePluginHostServices host, string address, int port, string username, string password, bool useMqtt5 = false) =>
        new(Guid.NewGuid(), new Dictionary<string, string>
        {
            ["Host"] = address,
            ["Port"] = port.ToString(CultureInfo.InvariantCulture),
            ["TopicPrefix"] = prefix,
            ["Username"] = username,
            ["Password"] = password,
            ["UseMqtt5"] = useMqtt5 ? "true" : "false",
        }, host);

    private static FakePluginHostServices HostWithLease()
    {
        var lease = Substitute.For<IPluginConnectionLease>();
        lease.IsStillOwnedAsync(Arg.Any<CancellationToken>()).Returns(true);
        var ownership = Substitute.For<IPluginConnectionOwnership>();
        ownership.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(lease);
        return new FakePluginHostServices().With(ownership);
    }
}
