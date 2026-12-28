using AwesomeAssertions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Shared.Mqtt;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class Zigbee2MqttIngestBehaviourTests
{
    private const string Devices = "zigbee2mqtt/bridge/devices";
    private const string Lamp = """{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}""";
    private const string Plug = """{"ieee_address":"0x02","friendly_name":"plug","type":"EndDevice","definition":{"model":"two","exposes":[]}}""";
    private const string Fan = """{"ieee_address":"0x03","friendly_name":"fan","type":"EndDevice","definition":{"model":"three","exposes":[]}}""";

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed record Instance(
        Zigbee2MqttPlugin Plugin,
        FakeMqttConnection Connection,
        FakeMqttBroker Broker,
        IDeviceEventSink Events,
        RecordingLogger Logger,
        ManualClock Clock) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Plugin.DisposeAsync();
    }

    private static async Task<Instance> StartAsync(Dictionary<string, string>? extra = null)
    {
        var connection = new FakeMqttConnection();
        var broker = new FakeMqttBroker(connection);
        var events = Substitute.For<IDeviceEventSink>();
        var logger = new RecordingLogger();
        var clock = new ManualClock();
        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(events);
        host.Logger.Returns(logger);
        host.TryGet<TimeProvider>().Returns(clock);
        host.TryGet<IPluginConnectionOwnership>().Returns(new FakeIngestOwnership());
        host.TryGet<IMqttBroker>().Returns(broker);
        var config = new Dictionary<string, string> { ["Host"] = "broker.example", ["TopicPrefix"] = "zigbee2mqtt" };
        foreach (var (key, value) in extra ?? []) config[key] = value;

        var plugin = new Zigbee2MqttPlugin(Guid.NewGuid(), config, host) { LeaseProbeInterval = TimeSpan.FromHours(1) };
        await plugin.StartAsync(CancellationToken.None);
        return new Instance(plugin, connection, broker, events, logger, clock);
    }

    private static string Snapshot(params string[] entries) => "[" + string.Join(",", entries) + "]";

    [Fact]
    public async Task Stops_that_overlap_the_disposal_end_without_an_error()
    {
        var instance = await StartAsync();
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        instance.Connection.CloseCompletion = closing.Task;

        var first = instance.Plugin.StopAsync(default);
        var disposal = instance.Plugin.DisposeAsync().AsTask();
        var second = instance.Plugin.StopAsync(default);
        closing.SetResult();

        await Task.WhenAll(first, disposal, second).WaitAsync(TimeSpan.FromSeconds(5));
        await instance.Plugin.Invoking(plugin => plugin.StartAsync(default)).Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task Commands_under_way_when_the_plugin_is_disposed_run_to_their_end()
    {
        await using var instance = await StartAsync();
        await instance.Connection.DeliverAsync(Devices, Snapshot(Lamp));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        instance.Connection.PublishCompletion = release.Task;
        var publishing = instance.Plugin.SendDeviceCommandAsync("0x01", "raw", """{"state":"ON"}""", default);
        var queued = instance.Plugin.SendDeviceCommandAsync("0x01", "raw", """{"state":"OFF"}""", default);

        await instance.Plugin.DisposeAsync();
        release.SetResult();

        await Task.WhenAll(publishing, queued).WaitAsync(TimeSpan.FromSeconds(5));
        instance.Connection.Published.Select(message => message.Payload)
            .Should().Equal("""{"state":"ON"}""", """{"state":"OFF"}""");
    }

    [Theory]
    [InlineData("""{"type":"device_leave","friendly_name":"lamp"}""")]
    [InlineData("""{"type":"device_leave","data":{"friendly_name":"lamp"}}""")]
    public async Task A_leave_naming_only_the_friendly_name_starts_the_grace_of_that_device(string leave)
    {
        await using var instance = await StartAsync();
        await instance.Connection.DeliverAsync(Devices, Snapshot(Lamp, Plug));
        await instance.Connection.DeliverAsync("zigbee2mqtt/bridge/event", leave);

        instance.Clock.Now += TimeSpan.FromMinutes(11);
        await instance.Connection.DeliverAsync(Devices, Snapshot(Plug));

        await instance.Events.Received(1).DeviceRemovedAsync("0x01", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("""{"type":"device_interview","data":{"ieee_address":"0x01"}}""")]
    [InlineData("""{"type":"device_leave","data":{"ieee_address":"0x99","friendly_name":"other"}}""")]
    public async Task An_event_of_another_type_or_for_an_unknown_device_starts_no_grace(string bridgeEvent)
    {
        await using var instance = await StartAsync();
        await instance.Connection.DeliverAsync(Devices, Snapshot(Lamp, Plug));
        await instance.Connection.DeliverAsync("zigbee2mqtt/bridge/event", bridgeEvent);

        instance.Clock.Now += TimeSpan.FromMinutes(11);
        await instance.Connection.DeliverAsync(Devices, Snapshot(Plug));

        await instance.Events.DidNotReceive().DeviceRemovedAsync("0x01", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("""{"status":"ok","data":{"id":"lamp"}}""", true)]
    [InlineData("""{"status":"ok","data":{"friendly_name":"lamp"}}""", true)]
    [InlineData("""{"status":"ok","data":{"ieee_address":"0x01"}}""", true)]
    [InlineData("""{"status":"error","data":{"id":"0x01"}}""", false)]
    [InlineData("""{"status":"ok","data":"0x01"}""", false)]
    [InlineData("""{"status":"ok","data":{"id":"nobody"}}""", false)]
    public async Task A_remove_response_removes_the_device_it_names(string response, bool removed)
    {
        await using var instance = await StartAsync();
        await instance.Connection.DeliverAsync(Devices, Snapshot(Lamp, Plug));

        await instance.Connection.DeliverAsync("zigbee2mqtt/bridge/response/device/remove", response);

        await instance.Events.Received(removed ? 1 : 0).DeviceRemovedAsync("0x01", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("0", 10)]
    [InlineData("soon", 10)]
    public async Task A_missing_device_is_removed_after_the_configured_grace(string graceMinutes, int effectiveMinutes)
    {
        await using var instance = await StartAsync(new() { ["RemovalGraceMinutes"] = graceMinutes });
        await instance.Connection.DeliverAsync(Devices, Snapshot(Lamp, Plug));
        await instance.Connection.DeliverAsync(Devices, Snapshot(Plug));

        instance.Clock.Now += TimeSpan.FromMinutes(effectiveMinutes) - TimeSpan.FromSeconds(1);
        await instance.Connection.DeliverAsync(Devices, Snapshot(Plug));
        await instance.Events.DidNotReceive().DeviceRemovedAsync("0x01", Arg.Any<CancellationToken>());

        instance.Clock.Now += TimeSpan.FromSeconds(1);
        await instance.Connection.DeliverAsync(Devices, Snapshot(Plug));
        await instance.Events.Received(1).DeviceRemovedAsync("0x01", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_refused_mass_removal_is_warned_about_once_until_a_snapshot_is_accepted()
    {
        await using var instance = await StartAsync();
        await instance.Connection.DeliverAsync(Devices, Snapshot(Lamp, Plug, Fan));

        await instance.Connection.DeliverAsync(Devices, Snapshot(Lamp));
        await instance.Connection.DeliverAsync(Devices, Snapshot(Lamp));
        instance.Logger.Warnings.Count(w => w.Contains("would remove 2 of 3 known devices", StringComparison.Ordinal)).Should().Be(1);

        await instance.Connection.DeliverAsync(Devices, Snapshot(Lamp, Plug, Fan));
        await instance.Connection.DeliverAsync(Devices, Snapshot(Fan));
        instance.Logger.Warnings.Count(w => w.Contains("would remove 2 of 3 known devices", StringComparison.Ordinal)).Should().Be(2);
        await instance.Events.DidNotReceiveWithAnyArgs().DeviceRemovedAsync(default!, default);
    }

    [Fact]
    public async Task The_device_limit_is_warned_about_once()
    {
        await using var instance = await StartAsync();
        var ids = Enumerable.Range(0, Zigbee2MqttDeviceInventory.MaxKnownDevices).Select(i => $"0x{i:x}").ToList();
        await instance.Connection.DeliverAsync(Devices, Entries(ids));

        var withNewcomer = ids.Skip(1).Append("0xnew").ToList();
        await instance.Connection.DeliverAsync(Devices, Entries(withNewcomer));
        await instance.Connection.DeliverAsync(Devices, Entries(withNewcomer));

        instance.Logger.Warnings.Count(w => w.Contains("Not adding Zigbee2MQTT device 0xnew", StringComparison.Ordinal)).Should().Be(1);
        await instance.Events.DidNotReceive().DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(device => device.SourceId == "0xnew"), Arg.Any<CancellationToken>());

        static string Entries(IEnumerable<string> ids) => Snapshot([.. ids.Select(id =>
            "{\"ieee_address\":\"" + id + "\",\"friendly_name\":\"n" + id + "\",\"type\":\"EndDevice\",\"definition\":{\"model\":\"m\",\"exposes\":[]}}")]);
    }

    [Theory]
    [InlineData("-5", null)]
    [InlineData("soon", 60)]
    [InlineData(null, 60)]
    public async Task The_command_expiry_falls_back_to_sixty_seconds_and_a_non_positive_value_turns_it_off(string? configured, int? expiry)
    {
        await using var instance = await StartAsync(configured is null ? null : new() { ["CommandExpirySeconds"] = configured });

        await instance.Plugin.SendDeviceCommandAsync("lamp", "state", """{"state":"ON"}""", CancellationToken.None);

        instance.Connection.Published.Should().ContainSingle().Which.ExpirySeconds.Should().Be(expiry);
    }

    [Fact]
    public async Task A_port_that_is_not_a_number_falls_back_to_the_default_port()
    {
        await using var instance = await StartAsync(new() { ["Port"] = "mqtt" });

        instance.Broker.Options.Should().ContainSingle().Which.Port.Should().Be(1883);
    }

    [Fact]
    public async Task A_login_the_broker_refuses_is_named_in_the_health()
    {
        await using var instance = await StartAsync(new() { ["Username"] = "reeve-user", ["Password"] = "wrong-secret" });
        instance.Connection.IsConnected = false;
        instance.Connection.ConnectRefusal = MqttConnectRefusal.Login;

        var health = instance.Plugin.GetHealth();

        health.Status.Should().Be(PluginHealthStatus.Degraded);
        health.Message.Should().Contain("broker.example:1883 refuses the login").And.NotContainAny("reeve-user", "wrong-secret");
    }

    [Theory]
    [InlineData("true", "does not accept MQTT 5. Turn \"Use MQTT 5\" off.")]
    [InlineData("false", "does not accept MQTT 3.1.1. Turn \"Use MQTT 5\" on.")]
    public async Task A_broker_that_refuses_the_mqtt_version_is_named_with_the_setting_that_helps(string useMqtt5, string advice)
    {
        await using var instance = await StartAsync(new() { ["UseMqtt5"] = useMqtt5 });
        instance.Connection.IsConnected = false;
        instance.Connection.ConnectRefusal = MqttConnectRefusal.ProtocolVersion;

        instance.Plugin.GetHealth().Should().Match<PluginHealthReport>(health =>
            health.Status == PluginHealthStatus.Degraded && health.Message!.Contains(advice));
    }

    [Fact]
    public async Task Subscriptions_the_broker_refuses_are_named_in_the_health()
    {
        await using var instance = await StartAsync();
        await instance.Connection.DeliverAsync("zigbee2mqtt/bridge/state", "online");
        instance.Connection.RefusedSubscriptions = 2;

        instance.Plugin.GetHealth().Should().Match<PluginHealthReport>(health =>
            health.Status == PluginHealthStatus.Degraded && health.Message!.Contains("refuses 2 subscription(s)"));
    }

    [Fact]
    public async Task The_bridge_state_drives_the_health_report()
    {
        await using var instance = await StartAsync();

        await instance.Connection.DeliverAsync("zigbee2mqtt/bridge/state", """{"state":"offline"}""");
        var offline = instance.Plugin.GetHealth();
        offline.Status.Should().Be(PluginHealthStatus.Unhealthy);
        offline.Message.Should().Be("Bridge state reported 'offline'.");

        await instance.Connection.DeliverAsync("zigbee2mqtt/bridge/state", "online");
        var online = instance.Plugin.GetHealth();
        online.Status.Should().Be(PluginHealthStatus.Healthy);
        online.Message.Should().Be("Connected to broker.example:1883.");
    }

    [Fact]
    public async Task Ingested_state_of_a_discovered_device_is_reported_canonically_and_of_an_unknown_device_raw()
    {
        await using var instance = await StartAsync();
        await instance.Connection.DeliverAsync(Devices, Snapshot(Lamp));

        await instance.Plugin.IngestDeviceStateAsync(new DeviceStateMessage("0x01", new Dictionary<string, object> { ["state"] = "ON" }));
        await instance.Plugin.IngestDeviceStateAsync(new DeviceStateMessage("stranger", new Dictionary<string, object> { ["state"] = "ON" }));

        await instance.Events.Received(1).DeviceStateChangedAsync(
            "0x01", Arg.Any<CanonicalDevice>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await instance.Events.Received(1).DeviceStateChangedAsync("stranger", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("/ZIGBEE2MQTT/lamp/")]
    [InlineData("Zigbee2Mqtt/lamp")]
    public async Task An_inbound_topic_matches_the_prefix_without_case_and_surrounding_slashes(string topic)
    {
        await using var instance = await StartAsync();
        var handler = instance.Connection.Subscriptions.Single(s => s.TopicFilter == "zigbee2mqtt/+").Handler;

        await handler(new MqttInboundMessage(topic, """{"state":"ON"}"""), CancellationToken.None);

        await instance.Events.Received(1).DeviceStateChangedAsync("lamp", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_prefix_with_slashes_is_trimmed_and_blank_credentials_are_left_out()
    {
        await using var instance = await StartAsync(new()
        {
            ["TopicPrefix"] = "/home/z2m/",
            ["Username"] = "  ",
            ["Password"] = "",
            ["CaFile"] = " ",
        });

        instance.Connection.Subscriptions.Should().Contain(s => s.TopicFilter == "home/z2m/bridge/devices");
        var options = instance.Broker.Options.Should().ContainSingle().Subject;
        options.Username.Should().BeNull();
        options.Password.Should().BeNull();
        options.CaFilePath.Should().BeNull();
    }
}
