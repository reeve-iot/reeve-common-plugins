using AwesomeAssertions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Shared.Mqtt;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class Zigbee2MqttIngestLeaseTests
{
    private const string IngestLease = "mqtt-ingest";
    private const string Lamp = """[{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}]""";

    private static readonly DeviceCommand SwitchOn =
        DeviceCommand.Single(DeviceType.Switch, DeviceCommandValue.Toggle("switch.channels[1].isOn", true));

    private sealed record Replica(
        Zigbee2MqttPlugin Plugin,
        FakeMqttBroker Egress,
        FakeIngestOwnership Ownership,
        IDeviceEventSink Events,
        RecordingLogger Logger) : IAsyncDisposable
    {
        public FakeMqttConnection Connection => Egress.Created[^1];

        public ValueTask DisposeAsync() => Plugin.DisposeAsync();
    }

    private static Replica Create(
        bool grants = true,
        Dictionary<string, string>? config = null,
        bool withOwnership = true,
        TimeSpan? probeInterval = null,
        TimeSpan? retryInterval = null)
    {
        var egress = new FakeMqttBroker();
        var ownership = new FakeIngestOwnership { Grants = grants };
        var events = Substitute.For<IDeviceEventSink>();
        var logger = new RecordingLogger();
        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(events);
        host.Logger.Returns(logger);
        host.TryGet<IMqttBroker>().Returns(egress);
        host.TryGet<IPluginConnectionOwnership>().Returns(withOwnership ? ownership : null);

        config ??= new Dictionary<string, string>
        {
            ["Host"] = "broker.local",
            ["Port"] = "1883",
            ["TopicPrefix"] = "zigbee2mqtt",
        };

        var plugin = new Zigbee2MqttPlugin(Guid.NewGuid(), config, host)
        {
            LeaseRetryInterval = retryInterval ?? TimeSpan.FromMilliseconds(20),
            LeaseProbeInterval = probeInterval ?? TimeSpan.FromMilliseconds(20),
        };
        return new Replica(plugin, egress, ownership, events, logger);
    }

    [Fact]
    public async Task The_replica_that_takes_the_ingest_lease_connects_to_the_broker_the_owner_typed()
    {
        await using var replica = Create();

        await replica.Plugin.StartAsync(CancellationToken.None);

        replica.Ownership.AcquiredResources.Should().Equal(IngestLease);
        var options = replica.Egress.Options.Should().ContainSingle().Subject;
        options.Host.Should().Be("broker.local");
        options.Port.Should().Be(1883);
        replica.Connection.ConnectCount.Should().Be(1);
        replica.Connection.Subscriptions.Should().Contain(s => s.TopicFilter == "zigbee2mqtt/+");
        replica.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_replica_without_the_lease_opens_no_connection_and_reports_a_healthy_standby()
    {
        await using var replica = Create(grants: false);

        await replica.Plugin.StartAsync(CancellationToken.None);
        await Eventually.HoldsAsync(() => replica.Ownership.AcquireAttempts >= 3, "the follower keeps asking for the lease");

        replica.Egress.Created.Should().BeEmpty("only the lease holder holds a broker session");
        var health = replica.Plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.Healthy);
        health.Message.Should().Contain("does not hold the ingest lease");
    }

    [Fact]
    public async Task A_follower_connects_once_it_takes_the_lease()
    {
        await using var replica = Create(grants: false);
        await replica.Plugin.StartAsync(CancellationToken.None);

        replica.Ownership.Grants = true;

        await Eventually.HoldsAsync(() => replica.Egress.Created.Count == 1 && replica.Connection.ConnectCount == 1,
            "the replica that gains the lease connects");
        await replica.Connection.DeliverAsync("zigbee2mqtt/bridge/devices", Lamp);
        await replica.Events.Received(1).DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_acquire_that_throws_is_retried_and_does_not_fail_the_start()
    {
        await using var replica = Create();
        replica.Ownership.AcquireFailure = new InvalidOperationException("database unavailable");

        await replica.Plugin.StartAsync(CancellationToken.None);

        await Eventually.HoldsAsync(() => replica.Egress.Created.Count == 1 && replica.Connection.ConnectCount == 1,
            "a transient acquire failure is retried on the interval");
    }

    [Fact]
    public async Task Losing_the_lease_closes_the_connection_and_forgets_the_device_registry()
    {
        await using var replica = Create();
        await replica.Plugin.StartAsync(CancellationToken.None);
        var connection = replica.Connection;
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", Lamp);
        replica.Ownership.Grants = false;

        replica.Ownership.Current!.Lose();

        await Eventually.HoldsAsync(() => connection.Disposed, "a lost lease closes the broker session");
        await Eventually.HoldsAsync(() => replica.Ownership.Current!.Disposed, "the lost lease is disposed");
        (await replica.Plugin.RedescribeDeviceAsync("0x01", new RedescribeOptions(), CancellationToken.None))
            .Should().BeOfType<RedescribeResult.NotOwner>();
        await replica.Plugin.SendDeviceCommandAsync("0x01", SwitchOn, CancellationToken.None);
        replica.Ownership.ForwardedTyped.Should().ContainSingle();
        connection.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task A_replica_that_takes_the_lease_but_cannot_open_the_broker_session_reports_the_failure()
    {
        await using var replica = Create(retryInterval: TimeSpan.FromHours(1));
        replica.Egress.Failure = new InvalidOperationException("broker not on the granted allowlist");

        await replica.Plugin.StartAsync(CancellationToken.None);

        var health = replica.Plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.Unhealthy);
        health.Message.Should().Contain("broker.local:1883").And.Contain("broker not on the granted allowlist");
        replica.Ownership.Current!.Disposed.Should().BeTrue("a replica that cannot connect does not keep the lease");
    }

    [Fact]
    public async Task A_replica_that_cannot_check_the_lease_reports_degraded()
    {
        await using var replica = Create(retryInterval: TimeSpan.FromHours(1));
        replica.Ownership.AcquireFailure = new InvalidOperationException("database unavailable");

        await replica.Plugin.StartAsync(CancellationToken.None);

        replica.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
    }

    [Fact]
    public async Task A_holder_whose_broker_link_drops_after_the_bridge_was_online_stops_reporting_connected()
    {
        await using var replica = Create();
        await replica.Plugin.StartAsync(CancellationToken.None);
        await replica.Connection.DeliverAsync("zigbee2mqtt/bridge/state", """{"state":"online"}""");
        replica.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);

        replica.Connection.IsConnected = false;

        var health = replica.Plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.Degraded);
        health.Message.Should().Contain("Connecting");
        (await replica.Plugin.CollectAsync(CancellationToken.None))["bridgeOnline"].Should().Be(false);
    }

    [Fact]
    public async Task A_lease_that_signals_its_loss_closes_the_connection_before_the_next_probe()
    {
        await using var replica = Create(probeInterval: TimeSpan.FromHours(1));
        await replica.Plugin.StartAsync(CancellationToken.None);
        var connection = replica.Connection;
        replica.Ownership.Grants = false;

        replica.Ownership.Current!.SignalLost();

        await Eventually.HoldsAsync(() => connection.Disposed, "the lease's Lost token fences at once");
    }

    [Fact]
    public async Task A_probe_that_answers_not_owned_is_a_loss()
    {
        await using var replica = Create();
        await replica.Plugin.StartAsync(CancellationToken.None);
        var connection = replica.Connection;
        replica.Ownership.Grants = false;

        replica.Ownership.Current!.AnswerNotOwned();

        await Eventually.HoldsAsync(() => connection.Disposed, "the holder self-fences when the probe says it lost the lease");
        replica.Plugin.GetHealth().Message.Should().StartWith("Standby");
    }

    [Fact]
    public async Task A_probe_that_throws_is_a_loss()
    {
        await using var replica = Create();
        await replica.Plugin.StartAsync(CancellationToken.None);
        var connection = replica.Connection;
        replica.Ownership.Grants = false;

        replica.Ownership.Current!.FailProbes();

        await Eventually.HoldsAsync(() => connection.Disposed, "an unanswered probe cannot prove the lease is still held");
    }

    [Fact]
    public async Task After_a_loss_the_replica_takes_the_lease_again_with_a_fresh_connection_and_rediscovers()
    {
        await using var replica = Create();
        await replica.Plugin.StartAsync(CancellationToken.None);
        var first = replica.Connection;
        await first.DeliverAsync("zigbee2mqtt/bridge/devices", Lamp);

        replica.Ownership.Current!.Lose();

        await Eventually.HoldsAsync(() => replica.Egress.Created.Count == 2 && replica.Connection.ConnectCount == 1,
            "a replica that takes the lease again opens a new session");
        first.Disposed.Should().BeTrue();
        replica.Ownership.Leases.Should().HaveCount(2);
        replica.Ownership.Leases[0].Disposed.Should().BeTrue();
        (await replica.Plugin.RedescribeDeviceAsync("0x01", new RedescribeOptions(), CancellationToken.None))
            .Should().BeOfType<RedescribeResult.NotSupported>("the new tenure serves only what its own bridge snapshot says");
        var stale = () => replica.Plugin.SendDeviceCommandAsync("0x01", SwitchOn, CancellationToken.None);
        await stale.Should().ThrowAsync<KeyNotFoundException>();
        await replica.Connection.DeliverAsync("zigbee2mqtt/bridge/devices", Lamp);
        await replica.Events.Received(2).DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>());
        await replica.Plugin.SendDeviceCommandAsync("0x01", SwitchOn, CancellationToken.None);
        replica.Connection.Published.Should().ContainSingle().Which.Topic.Should().Be("zigbee2mqtt/0x01/set");
    }

    [Fact]
    public async Task Stop_releases_the_lease_and_closes_the_connection()
    {
        var replica = Create();
        await replica.Plugin.StartAsync(CancellationToken.None);
        var connection = replica.Connection;
        var lease = replica.Ownership.Current!;

        await replica.Plugin.StopAsync(CancellationToken.None);

        connection.Disposed.Should().BeTrue();
        lease.Disposed.Should().BeTrue("a released lease lets a peer take over at once, not after the TTL");
        replica.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Unknown);
        await replica.Plugin.DisposeAsync();
    }

    [Fact]
    public async Task A_stopped_follower_that_starts_again_takes_the_lease()
    {
        await using var replica = Create(grants: false);
        await replica.Plugin.StartAsync(CancellationToken.None);
        await replica.Plugin.StopAsync(CancellationToken.None);
        replica.Ownership.Grants = true;

        await replica.Plugin.StartAsync(CancellationToken.None);

        replica.Connection.ConnectCount.Should().Be(1);
    }

    [Fact]
    public async Task The_holder_publishes_commands_on_its_own_connection_and_never_forwards()
    {
        await using var replica = Create();
        await replica.Plugin.StartAsync(CancellationToken.None);
        await replica.Connection.DeliverAsync("zigbee2mqtt/bridge/devices", Lamp);

        await replica.Plugin.SendDeviceCommandAsync("0x01", SwitchOn, CancellationToken.None);
        await replica.Plugin.SendDeviceCommandAsync("0x01", "state", """{"state":"OFF"}""", CancellationToken.None);
        await replica.Plugin.TriggerResyncAsync(CancellationToken.None);

        replica.Connection.Published.Select(m => m.Topic).Should().Equal("zigbee2mqtt/0x01/set", "zigbee2mqtt/0x01/set");
        replica.Ownership.ForwardedTyped.Should().BeEmpty();
        replica.Ownership.ForwardedRaw.Should().BeEmpty();
        replica.Ownership.ForwardedResyncs.Should().BeEmpty();
    }

    [Fact]
    public async Task A_follower_forwards_typed_and_raw_commands_and_resync_to_the_holder_of_the_ingest_lease()
    {
        await using var replica = Create(grants: false);
        await replica.Plugin.StartAsync(CancellationToken.None);

        await replica.Plugin.SendDeviceCommandAsync("0x01", SwitchOn, CancellationToken.None);
        await replica.Plugin.SendDeviceCommandAsync("0x02", "state", """{"state":"OFF"}""", CancellationToken.None);
        await replica.Plugin.TriggerResyncAsync(CancellationToken.None);

        replica.Ownership.ForwardedTyped.Should().Equal((IngestLease, "0x01", SwitchOn));
        replica.Ownership.ForwardedRaw.Should().Equal((IngestLease, "0x02", "state", """{"state":"OFF"}"""));
        replica.Ownership.ForwardedResyncs.Should().Equal(IngestLease);
        replica.Egress.Created.Should().BeEmpty();
    }

    public static TheoryData<Exception> HolderFailures() => new()
    {
        new PluginHolderUnavailableException(IngestLease, PluginHolderUnavailableReason.NoHolder),
        new PluginHolderCallUnconfirmedException(IngestLease),
        new PluginHolderCallFailedException(IngestLease, "error"),
        new OperationCanceledException(),
    };

    [Theory]
    [MemberData(nameof(HolderFailures))]
    public async Task A_forwarded_command_that_fails_surfaces_the_holder_outcome_once_without_a_retry(Exception failure)
    {
        await using var replica = Create(grants: false);
        await replica.Plugin.StartAsync(CancellationToken.None);
        replica.Ownership.ForwardFailure = failure;

        var typed = () => replica.Plugin.SendDeviceCommandAsync("0x01", SwitchOn, CancellationToken.None);
        var raw = () => replica.Plugin.SendDeviceCommandAsync("0x01", "state", "{}", CancellationToken.None);
        var resync = () => replica.Plugin.TriggerResyncAsync(CancellationToken.None);

        (await typed.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(failure);
        (await raw.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(failure);
        (await resync.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(failure);
        replica.Ownership.ForwardedTyped.Should().ContainSingle();
        replica.Ownership.ForwardedRaw.Should().ContainSingle();
        replica.Ownership.ForwardedResyncs.Should().ContainSingle();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("mqtt://broker.local")]
    [InlineData("broker.local:1884")]
    public async Task A_missing_or_malformed_broker_address_is_not_configured_and_takes_no_lease(string? host)
    {
        var config = new Dictionary<string, string> { ["TopicPrefix"] = "zigbee2mqtt" };
        if (host is not null) config["Host"] = host;
        await using var replica = Create(config: config);

        await replica.Plugin.StartAsync(CancellationToken.None);

        var health = replica.Plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().Contain("Host");
        replica.Ownership.AcquireAttempts.Should().Be(0);
        replica.Egress.Created.Should().BeEmpty();
    }

    [Theory]
    [InlineData("localhost", "localhost")]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("[::1]", "::1")]
    public async Task A_loopback_broker_the_owner_typed_is_connected_to(string host, string connected)
    {
        await using var replica = Create(config: new Dictionary<string, string> { ["Host"] = host });

        await replica.Plugin.StartAsync(CancellationToken.None);

        replica.Egress.Options.Single().Host.Should().Be(connected);
    }

    [Fact]
    public async Task A_bracketed_ipv6_broker_is_connected_without_brackets()
    {
        await using var replica = Create(config: new Dictionary<string, string> { ["Host"] = "[fd00::20]" });

        await replica.Plugin.StartAsync(CancellationToken.None);

        replica.Egress.Options.Single().Host.Should().Be("fd00::20");
    }

    [Fact]
    public async Task Without_connection_ownership_from_the_host_the_start_fails()
    {
        await using var replica = Create(withOwnership: false);

        var start = () => replica.Plugin.StartAsync(CancellationToken.None);

        await start.Should().ThrowAsync<InvalidOperationException>();
        replica.Egress.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_saved_from_the_schema_with_TLS_on_connects_over_TLS_on_the_TLS_port()
    {
        var config = new Zigbee2MqttPluginFactory().ConfigurationSchema
            .Where(field => field.DefaultValue is not null)
            .ToDictionary(field => field.Name, field => field.DefaultValue!);
        config["Host"] = "broker.local";
        config["UseTls"] = "true";
        await using var replica = Create(config: config);

        await replica.Plugin.StartAsync(CancellationToken.None);

        var options = replica.Egress.Options.Should().ContainSingle().Subject;
        options.UseTls.Should().BeTrue();
        options.Port.Should().Be(8883, "the schema writes no port, so the TLS default applies");
    }

    [Fact]
    public async Task A_new_tenure_subscribes_nested_names_again_and_forgets_the_bridge_state_of_the_last()
    {
        const string nested = """[{"ieee_address":"0x01","friendly_name":"room/lamp","type":"EndDevice","definition":{"model":"one","exposes":[]}}]""";
        await using var replica = Create();
        await replica.Plugin.StartAsync(CancellationToken.None);
        await replica.Connection.DeliverAsync("zigbee2mqtt/bridge/devices", nested);
        await replica.Connection.DeliverAsync("zigbee2mqtt/bridge/state", "offline");
        replica.Connection.Subscriptions.Should().Contain(s => s.TopicFilter == "zigbee2mqtt/room/lamp");

        replica.Ownership.Current!.Lose();
        await Eventually.HoldsAsync(() => replica.Egress.Created.Count == 2 && replica.Connection.ConnectCount == 1,
            "a replica that takes the lease again opens a new session");

        var health = replica.Plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.Healthy);
        health.Message.Should().Be("Connected to broker.local:1883.");
        await replica.Connection.DeliverAsync("zigbee2mqtt/bridge/devices", nested);
        replica.Connection.Subscriptions.Should().Contain(s => s.TopicFilter == "zigbee2mqtt/room/lamp");
        replica.Connection.Subscriptions.Should().Contain(s => s.TopicFilter == "zigbee2mqtt/room/lamp/availability");
    }

    [Fact]
    public async Task Each_tenure_warns_once_about_a_refused_mass_removal_and_the_device_limit()
    {
        await using var replica = Create();
        await replica.Plugin.StartAsync(CancellationToken.None);
        await WarnAsync(replica.Connection);

        replica.Ownership.Current!.Lose();
        await Eventually.HoldsAsync(() => replica.Egress.Created.Count == 2 && replica.Connection.ConnectCount == 1,
            "a replica that takes the lease again opens a new session");
        await WarnAsync(replica.Connection);

        replica.Logger.Warnings.Count(w => w.Contains("would remove 2 of 3 known devices", StringComparison.Ordinal)).Should().Be(2);
        replica.Logger.Warnings.Count(w => w.Contains("Not adding Zigbee2MQTT device 0xnew", StringComparison.Ordinal)).Should().Be(2);

        static async Task WarnAsync(FakeMqttConnection connection)
        {
            await connection.DeliverAsync("zigbee2mqtt/bridge/devices", Entries(["0xa", "0xb", "0xc"]));
            await connection.DeliverAsync("zigbee2mqtt/bridge/devices", Entries(["0xa"]));
            await connection.DeliverAsync("zigbee2mqtt/bridge/devices", Entries(["0xa"]));
            var ids = Enumerable.Range(0, Zigbee2MqttDeviceInventory.MaxKnownDevices).Select(i => $"0x{i:x}").ToList();
            await connection.DeliverAsync("zigbee2mqtt/bridge/devices", Entries(ids));
            await connection.DeliverAsync("zigbee2mqtt/bridge/devices", Entries([.. ids.Skip(1), "0xnew"]));
            await connection.DeliverAsync("zigbee2mqtt/bridge/devices", Entries([.. ids.Skip(1), "0xnew"]));
        }

        static string Entries(IEnumerable<string> ids) => "[" + string.Join(",", ids.Select(id =>
            "{\"ieee_address\":\"" + id + "\",\"friendly_name\":\"n" + id + "\",\"type\":\"EndDevice\",\"definition\":{\"model\":\"m\",\"exposes\":[]}}")) + "]";
    }

    [Fact]
    public async Task A_stopped_instance_reports_that_it_was_stopped()
    {
        await using var replica = Create();
        await replica.Plugin.StartAsync(CancellationToken.None);

        await replica.Plugin.StopAsync(CancellationToken.None);

        replica.Plugin.GetHealth().Message.Should().Be("Stopped.");
    }
}
