using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.Core;
using Reeve.Adapters.Protocol;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Mqtt;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class Zigbee2MqttBridgeConnectionTests
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Zigbee2MqttPlugin, FakeMqttEgress> EgressByPlugin = new();

    private static MqttConnectionOptions CapturedOptionsOf(Zigbee2MqttPlugin plugin)
    {
        EgressByPlugin.TryGetValue(plugin, out var egress).Should().BeTrue("CreatePlugin registered the egress");
        return egress!.Options.Should().ContainSingle("StartAsync on the lease holder opens one session").Subject;
    }

    private static DiscoveredDeviceMessage IngestMessage(string id, string name, string model = "one") =>
        new(id, "vendor", model, model, name, Array.Empty<string>(), new Dictionary<string, object>
        {
            ["z2mDevice"] = $"{{\"ieee_address\":\"{id}\",\"friendly_name\":\"{name}\",\"type\":\"EndDevice\",\"definition\":{{\"model\":\"{model}\",\"exposes\":[]}}}}",
        });

    private static string BridgeDevice(string model, string expose) =>
        "[{\"ieee_address\":\"0x01\",\"friendly_name\":\"room/lamp\",\"type\":\"Router\",\"definition\":{\"model\":\"" +
        model + "\",\"exposes\":[" + expose + "]}}]";

    private const string GangL1 = """{"type":"switch","endpoint":"l1","features":[{"type":"binary","name":"state","label":"State","property":"state_l1","endpoint":"l1","access":7,"value_on":"ON","value_off":"OFF","value_toggle":"TOGGLE"}]}""";
    private const string GangL2 = """{"type":"switch","endpoint":"l2","features":[{"type":"binary","name":"state","label":"State","property":"state_l2","endpoint":"l2","access":7,"value_on":"ON","value_off":"OFF","value_toggle":"TOGGLE"}]}""";

    [Fact]
    public async Task Redescribe_FollowsBridgeSnapshotAndChangedExposes()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", BridgeDevice("one", GangL1 + "," + GangL2));

        var discovered = (TypedDiscoveredDevice)events.ReceivedCalls().Last().GetArguments()[0]!;
        var first = (RedescribeResult.Described)await plugin.RedescribeDeviceAsync("0x01", new RedescribeOptions(), default);
        first.Devices.Should().ContainSingle().Which.Should().BeEquivalentTo(discovered);
        ((DiscoveredSwitchDevice)first.Devices.Single()).Channels.Select(c => (c.Index, c.SourceId))
            .Should().Equal((1, "l1"), (2, "l2"));

        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", BridgeDevice("two", GangL1));
        var changed = (RedescribeResult.Described)await plugin.RedescribeDeviceAsync("0x01", new RedescribeOptions(), default);
        ((DiscoveredSwitchDevice)changed.Devices.Single()).Channels.Select(c => (c.Index, c.SourceId))
            .Should().Equal((1, "l1"));
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task Redescribe_UsesLatestBridgeModelWhenHostRejectsDiscovery()
    {
        var (plugin, connection, events) = CreatePlugin();
        events.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (((DiscoveredSwitchDevice)call[0]!).Channels.Count == 1) throw new InvalidOperationException("host failure");
                return Task.CompletedTask;
            });
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", BridgeDevice("accepted", GangL1 + "," + GangL2));
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", BridgeDevice("rejected", GangL1));

        var result = (RedescribeResult.Described)await plugin.RedescribeDeviceAsync("0x01", new RedescribeOptions(), default);
        ((DiscoveredSwitchDevice)result.Devices.Single()).Channels.Select(c => c.SourceId).Should().Equal("l1");
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task Redescribe_MarksDeviceAbsentFromAcceptedSnapshotUnreachable()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", BridgeDevice("one", GangL1));
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", "[]");

        (await plugin.RedescribeDeviceAsync("0x01", new RedescribeOptions(), default))
            .Should().BeOfType<RedescribeResult.Unreachable>();
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task Redescribe_MarksUnparseableSnapshotEntryUnreachable()
    {
        var (plugin, connection, _) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", BridgeDevice("one", GangL1));
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", """[{"ieee_address":null,"friendly_name":null}]""");

        (await plugin.RedescribeDeviceAsync("0x01", new RedescribeOptions(), default))
            .Should().BeOfType<RedescribeResult.Unreachable>();
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task Redescribe_MarksExplicitlyRemovedDeviceUnreachable()
    {
        var (plugin, connection, _) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", BridgeDevice("one", GangL1));
        await connection.DeliverAsync("zigbee2mqtt/bridge/response/device/remove", """{"data":{"id":"0x01"},"status":"ok"}""");

        (await plugin.RedescribeDeviceAsync("0x01", new RedescribeOptions(), default))
            .Should().BeOfType<RedescribeResult.Unreachable>();
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task Redescribe_GuardedMassRemovalSnapshotKeepsPreviousStore()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        const string devices = """[{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[]}},{"ieee_address":"0x02","friendly_name":"plug","type":"EndDevice","definition":{"model":"two","exposes":[]}},{"ieee_address":"0x03","friendly_name":"fan","type":"EndDevice","definition":{"model":"three","exposes":[]}}]""";
        const string oneDevice = """[{"ieee_address":"0x03","friendly_name":"fan","type":"EndDevice","definition":{"model":"three","exposes":[]}},{"ieee_address":"0x04","friendly_name":"sensor","type":"EndDevice","definition":{"model":"four","exposes":[]}}]""";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", devices);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", oneDevice);

        (await plugin.RedescribeDeviceAsync("0x01", new RedescribeOptions(), default))
            .Should().BeOfType<RedescribeResult.Described>();
        (await plugin.RedescribeDeviceAsync("0x04", new RedescribeOptions(), default))
            .Should().BeOfType<RedescribeResult.Unreachable>("a snapshot refused as a mass removal admits no device it introduces");
        await events.Received(3).DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task Redescribe_ReportsUnknownAndNotReadySeparatelyAndRejectsInterview()
    {
        var (plugin, connection, _) = CreatePlugin();
        var beforeSnapshot = await plugin.RedescribeDeviceAsync("0x01", new RedescribeOptions(), default);
        beforeSnapshot.Should().BeOfType<RedescribeResult.NotSupported>()
            .Which.Reason.Should().Contain("not ready");
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", BridgeDevice("one", GangL1));
        var unknown = await plugin.RedescribeDeviceAsync("0x02", new RedescribeOptions(), default);
        unknown.Should().BeOfType<RedescribeResult.Unreachable>();
        var interview = await plugin.RedescribeDeviceAsync("0x01", new RedescribeOptions { Interview = true }, default);
        interview.Should().BeOfType<RedescribeResult.NotSupported>()
            .Which.Reason.Should().Contain("interview");
        connection.Published.Should().NotContain(message => message.Topic.Contains("interview", StringComparison.Ordinal));
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task IngestDiscoveredDevice_MergesIntoMultiDeviceRegistryWithoutStartingOtherRemovals()
    {
        var clock = new ManualClock();
        var (plugin, connection, events) = CreatePlugin(timeProvider: clock);
        await plugin.StartAsync(CancellationToken.None);
        const string snapshot = """[{"ieee_address":"0x01","friendly_name":"room/lamp","type":"EndDevice","definition":{"model":"one","exposes":[]}},{"ieee_address":"0x02","friendly_name":"room/plug","type":"EndDevice","definition":{"model":"two","exposes":[]}},{"ieee_address":"0x03","friendly_name":"room/fan","type":"EndDevice","definition":{"model":"three","exposes":[]}}]""";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);
        var subscriptions = connection.Subscriptions.Select(s => s.TopicFilter).ToHashSet();

        await plugin.IngestDiscoveredDeviceAsync(IngestMessage("0x04", "room/sensor"));

        connection.Unsubscribed.Should().BeEmpty();
        connection.Subscriptions.Select(s => s.TopicFilter).Should().Contain(subscriptions);
        connection.Subscriptions.Select(s => s.TopicFilter).Should().Contain("zigbee2mqtt/room/sensor");
        await events.DidNotReceive().DeviceRemovedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        clock.Now += TimeSpan.FromMinutes(11);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", """[{"ieee_address":"0x02","friendly_name":"room/plug","type":"EndDevice","definition":{"model":"two","exposes":[]}},{"ieee_address":"0x04","friendly_name":"room/sensor","type":"EndDevice","definition":{"model":"one","exposes":[]}}]""");
        await events.DidNotReceive().DeviceRemovedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task IngestDiscoveredDevice_RacingSnapshotPreservesDevicesFromBoth()
    {
        var (plugin, connection, events) = CreatePlugin();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        events.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>())
            .Returns(async _ => { entered.TrySetResult(); await release.Task; });
        await plugin.StartAsync(CancellationToken.None);
        var snapshot = connection.DeliverAsync("zigbee2mqtt/bridge/devices", """[{"ieee_address":"0x01","friendly_name":"room/lamp","type":"EndDevice","definition":{"model":"one","exposes":[]}}]""");
        await entered.Task;
        var ingest = plugin.IngestDiscoveredDeviceAsync(IngestMessage("0x02", "room/plug"));
        events.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceDiscoveredAsync))
            .Should().Be(1);
        release.TrySetResult();
        await Task.WhenAll(snapshot, ingest);
        await events.Received(2).DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>());
        connection.Subscriptions.Select(s => s.TopicFilter).Should().Contain("zigbee2mqtt/room/lamp").And.Contain("zigbee2mqtt/room/plug");
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task IngestDiscoveredDevice_ChangedFingerprintRediscoveryIsScopedToThatDevice()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", """[{"ieee_address":"0x01","friendly_name":"room/lamp","type":"EndDevice","definition":{"model":"one","exposes":[]}},{"ieee_address":"0x02","friendly_name":"room/plug","type":"EndDevice","definition":{"model":"two","exposes":[]}}]""");
        await plugin.IngestDiscoveredDeviceAsync(IngestMessage("0x01", "room/lamp", "changed"));
        connection.Unsubscribed.Should().BeEmpty();
        await events.Received(3).DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task IngestDiscoveredDevice_DoesNotRemoveOtherDeviceWhenBelowMassDeletionGuard()
    {
        var clock = new ManualClock();
        var (plugin, connection, events) = CreatePlugin(timeProvider: clock);
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", """[{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[]}}]""");
        await plugin.IngestDiscoveredDeviceAsync(IngestMessage("0x02", "plug"));
        clock.Now += TimeSpan.FromMinutes(11);
        await plugin.IngestDiscoveredDeviceAsync(IngestMessage("0x02", "plug"));
        await events.DidNotReceive().DeviceRemovedAsync("0x01", Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task IngestDiscoveredDevice_UnparseableEntryRemovesRetainedDescription()
    {
        var (plugin, connection, _) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", BridgeDevice("one", GangL1));
        var malformed = new DiscoveredDeviceMessage("0x01", "vendor", "bad", "bad", "lamp", Array.Empty<string>(),
            new Dictionary<string, object> { ["z2mDevice"] = "{\"ieee_address\":null,\"friendly_name\":null}" });

        await plugin.IngestDiscoveredDeviceAsync(malformed);

        (await plugin.RedescribeDeviceAsync("0x01", new RedescribeOptions(), default))
            .Should().BeOfType<RedescribeResult.Unreachable>();
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task IngestDiscoveredDevice_MetadataValueThatIsNeitherJsonNorTextIsRefusedAndTheDeviceIsSynthesized()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", "[]");
        var message = new DiscoveredDeviceMessage("0x07", "vendor", "one", "one", "room/listed", Array.Empty<string>(),
            new Dictionary<string, object> { ["z2mDevice"] = new List<string> { "{\"ieee_address\":\"0x99\"}" } });

        await plugin.IngestDiscoveredDeviceAsync(message);

        await events.Received(1).DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d is DiscoveredUnknownDevice && d.SourceId == "0x07" && d.FriendlyName == "room/listed"),
            Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task IngestDiscoveredDevice_UpdatesRetainedDescription()
    {
        var (plugin, connection, _) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", "[]");
        await plugin.IngestDiscoveredDeviceAsync(IngestMessage("0x01", "lamp"));

        (await plugin.RedescribeDeviceAsync("0x01", new RedescribeOptions(), default))
            .Should().BeOfType<RedescribeResult.Described>();
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task IngestDiscoveredDevice_RenameUnsubscribesOldFriendlyName()
    {
        var (plugin, connection, _) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", """[{"ieee_address":"0x01","friendly_name":"room/lamp","type":"EndDevice","definition":{"model":"one","exposes":[]}}]""");
        await plugin.IngestDiscoveredDeviceAsync(IngestMessage("0x01", "room/new-lamp"));
        connection.Unsubscribed.Should().Contain("zigbee2mqtt/room/lamp");
        connection.Subscriptions.Select(subscription => subscription.TopicFilter).Should().NotContain("zigbee2mqtt/room/lamp");
        await plugin.DisposeAsync();
    }

    private static (Zigbee2MqttPlugin plugin, FakeMqttConnection connection, IDeviceEventSink events) CreatePlugin(
        string? port = "1883",
        string? useTls = null,
        string? useMqtt5 = null,
        string? commandExpirySeconds = null,
        string topicPrefix = "zigbee2mqtt",
        Guid? instanceId = null,
        Microsoft.Extensions.Logging.ILogger? logger = null,
        TimeProvider? timeProvider = null,
        TimeSpan? leaseProbeInterval = null)
    {
        var connection = new FakeMqttConnection();
        var events = Substitute.For<IDeviceEventSink>();
        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(events);
        host.Logger.Returns(logger ?? NullLogger.Instance);
        if (timeProvider is not null) host.TryGet<TimeProvider>().Returns(timeProvider);
        host.TryGet<IPluginConnectionOwnership>().Returns(new FakeIngestOwnership());

        var egress = new FakeMqttEgress(connection);
        host.TryGet<IMqttEgress>().Returns(egress);

        var config = new Dictionary<string, string>
        {
            ["Host"] = "broker.example",
            ["TopicPrefix"] = topicPrefix,
        };
        if (port is not null) config["Port"] = port;
        if (useTls is not null) config["UseTls"] = useTls;
        if (useMqtt5 is not null) config["UseMqtt5"] = useMqtt5;
        if (commandExpirySeconds is not null) config["CommandExpirySeconds"] = commandExpirySeconds;

        var plugin = new Zigbee2MqttPlugin(instanceId ?? Guid.NewGuid(), config, host)
        {
            LeaseProbeInterval = leaseProbeInterval ?? TimeSpan.FromSeconds(10),
        };

        EgressByPlugin.Add(plugin, egress);
        return (plugin, connection, events);
    }

    [Fact]
    public async Task BridgeDevices_RediscoverySkipsIdenticalDefinitionAndEmitsChangedDefinitionOnce()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        const string first = """[{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}]""";
        const string changed = """[{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"two","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}]""";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", first);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", first);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", changed);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", changed);

        await events.Received(2).DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task BridgeDevices_RemovesAfterGraceAndReappearanceCancelsRemoval()
    {
        var clock = new ManualClock();
        var (plugin, connection, events) = CreatePlugin(timeProvider: clock);
        await plugin.StartAsync(CancellationToken.None);
        const string snapshot = """[{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}},{"ieee_address":"0x02","friendly_name":"plug","type":"EndDevice","definition":{"model":"two","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}]""";
        const string plugOnly = """[{"ieee_address":"0x02","friendly_name":"plug","type":"EndDevice","definition":{"model":"two","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}]""";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", plugOnly);
        clock.Now += TimeSpan.FromMinutes(9);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);
        await events.DidNotReceive().DeviceRemovedAsync("0x01", Arg.Any<CancellationToken>());

        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", plugOnly);
        clock.Now += TimeSpan.FromMinutes(11);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", plugOnly);
        await events.Received(1).DeviceRemovedAsync("0x01", Arg.Any<CancellationToken>());
        Func<Task> command = () => plugin.SendDeviceCommandAsync("0x01", new DeviceCommand(DeviceType.Switch, Array.Empty<DeviceCommandValue>()), CancellationToken.None);
        await command.Should().ThrowAsync<KeyNotFoundException>();
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task BridgeEvent_DeviceLeaveStartsGracePeriod()
    {
        var clock = new ManualClock();
        var (plugin, connection, events) = CreatePlugin(timeProvider: clock);
        await plugin.StartAsync(CancellationToken.None);
        const string both = """[{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}},{"ieee_address":"0x02","friendly_name":"plug","type":"EndDevice","definition":{"model":"two","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}]""";
        const string plugOnly = """[{"ieee_address":"0x02","friendly_name":"plug","type":"EndDevice","definition":{"model":"two","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}]""";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", both);
        await connection.DeliverAsync("zigbee2mqtt/bridge/event", """{"type":"device_leave","data":{"ieee_address":"0x01","friendly_name":"lamp"}}""");

        await events.DidNotReceive().DeviceRemovedAsync("0x01", Arg.Any<CancellationToken>());
        clock.Now += TimeSpan.FromMinutes(9);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", plugOnly);
        await events.DidNotReceive().DeviceRemovedAsync("0x01", Arg.Any<CancellationToken>());
        clock.Now += TimeSpan.FromMinutes(2);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", plugOnly);
        await events.Received(1).DeviceRemovedAsync("0x01", Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Theory]
    [InlineData("device_joined")]
    [InlineData("device_announce")]
    public async Task BridgeEvent_RejoinOrAnnounceCancelsLeaveGrace(string eventType)
    {
        var clock = new ManualClock();
        var (plugin, connection, events) = CreatePlugin(timeProvider: clock);
        await plugin.StartAsync(CancellationToken.None);
        const string both = """[{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[]}},{"ieee_address":"0x02","friendly_name":"plug","type":"EndDevice","definition":{"model":"two","exposes":[]}}]""";
        const string plugOnly = """[{"ieee_address":"0x02","friendly_name":"plug","type":"EndDevice","definition":{"model":"two","exposes":[]}}]""";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", both);
        await connection.DeliverAsync("zigbee2mqtt/bridge/event", """{"type":"device_leave","data":{"ieee_address":"0x01"}}""");
        clock.Now += TimeSpan.FromMinutes(9);
        await connection.DeliverAsync("zigbee2mqtt/bridge/event", $"{{\"type\":\"{eventType}\",\"data\":{{\"ieee_address\":\"0x01\"}}}}");
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", plugOnly);
        clock.Now += TimeSpan.FromMinutes(2);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", plugOnly);
        await events.DidNotReceive().DeviceRemovedAsync("0x01", Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task BridgeDevices_ReappearanceResetsGraceClock()
    {
        var clock = new ManualClock();
        var (plugin, connection, events) = CreatePlugin(timeProvider: clock);
        await plugin.StartAsync(CancellationToken.None);
        const string snapshot = """[{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}},{"ieee_address":"0x02","friendly_name":"plug","type":"EndDevice","definition":{"model":"two","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}]""";
        const string plugOnly = """[{"ieee_address":"0x02","friendly_name":"plug","type":"EndDevice","definition":{"model":"two","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}]""";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", plugOnly);
        clock.Now += TimeSpan.FromMinutes(9);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", plugOnly);
        clock.Now += TimeSpan.FromMinutes(3);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", plugOnly);
        await events.DidNotReceive().DeviceRemovedAsync("0x01", Arg.Any<CancellationToken>());
        clock.Now += TimeSpan.FromMinutes(8);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", plugOnly);
        await events.Received(1).DeviceRemovedAsync("0x01", Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task DeviceRemoveResponse_RemovesImmediatelyAndAllowsRediscovery()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        const string snapshot = """[{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}]""";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);
        await connection.DeliverAsync("zigbee2mqtt/bridge/response/device/remove", """{"data":{"id":"lamp"},"status":"ok"}""");
        await events.Received(1).DeviceRemovedAsync("0x01", Arg.Any<CancellationToken>());
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);
        await events.Received(2).DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task BridgeDevices_RetriesDiscoveryAfterHostFailure()
    {
        var (plugin, connection, events) = CreatePlugin();
        var calls = 0;
        events.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++calls == 1 ? throw new InvalidOperationException("transient") : Task.CompletedTask);
        await plugin.StartAsync(CancellationToken.None);
        const string snapshot = """[{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}]""";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);
        calls.Should().Be(2);
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task BridgeDevices_RetriesRemovalAfterHostFailure()
    {
        var (plugin, connection, events) = CreatePlugin();
        var calls = 0;
        events.DeviceRemovedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++calls == 1 ? throw new InvalidOperationException("transient") : Task.CompletedTask);
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", """[{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}]""");
        await connection.DeliverAsync("zigbee2mqtt/bridge/response/device/remove", """{"data":{"id":"0x01"},"status":"ok"}""");
        calls.Should().Be(1);
        await connection.DeliverAsync("zigbee2mqtt/bridge/response/device/remove", """{"data":{"id":"lamp"},"status":"ok"}""");
        calls.Should().Be(2);
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task BridgeDevices_RetriesSnapshotRemovalAfterHostFailure()
    {
        var clock = new ManualClock();
        var (plugin, connection, events) = CreatePlugin(timeProvider: clock);
        var calls = 0;
        events.DeviceRemovedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++calls == 1 ? throw new InvalidOperationException("transient") : Task.CompletedTask);
        await plugin.StartAsync(CancellationToken.None);
        const string both = """[{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[]}},{"ieee_address":"0x02","friendly_name":"plug","type":"EndDevice","definition":{"model":"two","exposes":[]}}]""";
        const string plugOnly = """[{"ieee_address":"0x02","friendly_name":"plug","type":"EndDevice","definition":{"model":"two","exposes":[]}}]""";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", both);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", plugOnly);
        clock.Now += TimeSpan.FromMinutes(11);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", plugOnly);
        calls.Should().Be(1);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", plugOnly);
        calls.Should().Be(2);
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task TriggerResyncAsync_ForcesRediscoveryOfIdenticalSnapshot()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        const string snapshot = """[{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}]""";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);
        await plugin.TriggerResyncAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);
        await events.Received(2).DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task BridgeStateReconnectForcesOneRediscovery()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        const string snapshot = """[{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}]""";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);
        await connection.DeliverAsync("zigbee2mqtt/bridge/state", "online");
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);
        await events.Received(2).DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task BridgeDevices_IgnoresCoordinatorOnlyMassDeletionSnapshot()
    {
        var clock = new ManualClock();
        var (plugin, connection, events) = CreatePlugin(timeProvider: clock);
        await plugin.StartAsync(CancellationToken.None);
        const string devices = """[{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}},{"ieee_address":"0x02","friendly_name":"plug","type":"EndDevice","definition":{"model":"two","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}]""";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", devices);
        const string coordinator = """[{"ieee_address":"0x00","friendly_name":"Coordinator","type":"Coordinator","software_build_id":"1","network_address":0}]""";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", coordinator);
        clock.Now += TimeSpan.FromMinutes(20);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", coordinator);
        await events.DidNotReceive().DeviceRemovedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task BridgeDevices_IgnoresSnapshotRemovingMoreThanHalfOfKnownDevices()
    {
        var clock = new ManualClock();
        var (plugin, connection, events) = CreatePlugin(timeProvider: clock);
        await plugin.StartAsync(CancellationToken.None);
        const string threeDevices = """[{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[]}},{"ieee_address":"0x02","friendly_name":"plug","type":"EndDevice","definition":{"model":"two","exposes":[]}},{"ieee_address":"0x03","friendly_name":"fan","type":"EndDevice","definition":{"model":"three","exposes":[]}}]""";
        const string oneDevice = """[{"ieee_address":"0x03","friendly_name":"fan","type":"EndDevice","definition":{"model":"three","exposes":[]}}]""";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", threeDevices);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", oneDevice);
        clock.Now += TimeSpan.FromMinutes(20);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", oneDevice);
        await events.DidNotReceive().DeviceRemovedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task BridgeDevices_AllowsLastDeviceToDisappearFromSingleDeviceHome()
    {
        var clock = new ManualClock();
        var (plugin, connection, events) = CreatePlugin(timeProvider: clock);
        await plugin.StartAsync(CancellationToken.None);
        const string withDevice = """[{"ieee_address":"0x00","friendly_name":"Coordinator","type":"Coordinator","software_build_id":"1","network_address":0},{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[]}}]""";
        const string coordinator = """[{"ieee_address":"0x00","friendly_name":"Coordinator","type":"Coordinator","software_build_id":"1","network_address":0}]""";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", withDevice);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", coordinator);
        clock.Now += TimeSpan.FromMinutes(11);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", coordinator);
        await events.Received(1).DeviceRemovedAsync("0x01", Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task BridgeDevices_RenameRemovesOldFriendlyNameRegistryAlias()
    {
        var (plugin, connection, _) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        const string definition = "\"type\":\"EndDevice\",\"definition\":{\"model\":\"one\",\"exposes\":[]}";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", $"[{{\"ieee_address\":\"0x01\",\"friendly_name\":\"old-name\",{definition}}}]");
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", $"[{{\"ieee_address\":\"0x01\",\"friendly_name\":\"new-name\",{definition}}}]");

        Func<Task> staleCommand = () => plugin.SendDeviceCommandAsync("old-name", new DeviceCommand(DeviceType.Switch, Array.Empty<DeviceCommandValue>()), CancellationToken.None);
        await staleCommand.Should().ThrowAsync<KeyNotFoundException>();
        await plugin.DisposeAsync();
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 10, 4, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task StartAsync_RegistersTheSixExpectedSubscriptions_AllBroadcastAtLeastOnce()
    {
        var (plugin, connection, _) = CreatePlugin();

        await plugin.StartAsync(CancellationToken.None);

        connection.Subscriptions.Select(s => s.TopicFilter).Should().BeEquivalentTo(new[]
        {
            "zigbee2mqtt/bridge/state",
            "zigbee2mqtt/bridge/devices",
            "zigbee2mqtt/bridge/event",
            "zigbee2mqtt/bridge/response/device/remove",
            "zigbee2mqtt/+",
            "zigbee2mqtt/+/availability",
        });
        connection.Subscriptions.Should().NotBeEmpty().And.OnlyContain(s =>
            s.ConsumeMode == MqttConsumeMode.Broadcast && s.Reliability == MqttReliability.AtLeastOnce);

        await plugin.DisposeAsync();
    }

    [Theory]
    [InlineData("kitchen/lamp")]
    [InlineData("a/b/c")]
    public async Task SlashFriendlyName_RoutesStateAndAvailability_AndCommandKeepsName(string friendlyName)
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        var discovery = """[{"ieee_address":"0x01","friendly_name":"__FRIENDLY__","type":"EndDevice","definition":{"model":"test","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}]"""
            .Replace("__FRIENDLY__", friendlyName, StringComparison.Ordinal);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", discovery);

        await connection.DeliverAsync($"zigbee2mqtt/{friendlyName}", "{}");
        await connection.DeliverAsync($"zigbee2mqtt/{friendlyName}/availability", "online");

        StateDeliveries(events, "0x01").Should().Be(1);
        await events.Received(1).DeviceAvailabilityChangedAsync("0x01", true, Arg.Any<CancellationToken>());

        await plugin.SendDeviceCommandAsync(friendlyName, "state", "{}", CancellationToken.None);
        connection.Published.Last().Topic.Should().Be($"zigbee2mqtt/{friendlyName}/set");
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task NestedNameSubscriptions_AreBroadcast()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", """[{"friendly_name":"living_room/lamp"}]""");

        connection.Subscriptions.Single(s => s.TopicFilter == "zigbee2mqtt/living_room/lamp").ConsumeMode
            .Should().Be(MqttConsumeMode.Broadcast);
        connection.Subscriptions.Single(s => s.TopicFilter == "zigbee2mqtt/living_room/lamp/availability").ConsumeMode
            .Should().Be(MqttConsumeMode.Broadcast);
        await connection.DeliverAsync("zigbee2mqtt/living_room/lamp/availability", """{"state":"online"}""");
        await events.Received(1).DeviceAvailabilityChangedAsync("living_room/lamp", true, Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task BridgeDevicesSnapshot_RemovesExactSubscriptionsForRemovedNestedNames()
    {
        var (plugin, connection, _) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", """[{"friendly_name":"room/lamp"}]""");
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", "[]");

        connection.Unsubscribed.Should().Contain("zigbee2mqtt/room/lamp").And.Contain("zigbee2mqtt/room/lamp/availability");
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task NonDefaultMultilevelTopicPrefix_RoutesNestedFriendlyName()
    {
        var (plugin, connection, events) = CreatePlugin(topicPrefix: "home/zigbee");
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("home/zigbee/bridge/devices", """[{"friendly_name":"room/lamp"}]""");
        await connection.DeliverAsync("home/zigbee/room/lamp", "{}");

        StateDeliveries(events, "room/lamp").Should().Be(1);
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task NestedNameWithWhitespace_RoutesUsingTrimmedCanonicalName()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", """[{"friendly_name":" room/lamp "}]""");
        connection.Subscriptions.Should().Contain(s => s.TopicFilter == "zigbee2mqtt/room/lamp");
        await connection.DeliverAsync("zigbee2mqtt/ room/lamp ", "{}");

        StateDeliveries(events, "room/lamp").Should().Be(0, "the broker publishes the raw name, which differs from the trimmed filter");
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task BridgeSnapshots_DiffExactSubscriptionsAndAllowRemovedNameToBeAddedAgain()
    {
        var (plugin, connection, _) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        const string snapshot = """[{"friendly_name":"room/lamp"},{"friendly_name":"single"}]""";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);
        var initialExactCount = connection.Subscriptions.Count(s => s.TopicFilter.StartsWith("zigbee2mqtt/room/lamp", StringComparison.Ordinal));
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);

        connection.Subscriptions.Count(s => s.TopicFilter.StartsWith("zigbee2mqtt/room/lamp", StringComparison.Ordinal)).Should().Be(initialExactCount);
        connection.Subscriptions.Should().NotContain(s => s.TopicFilter == "zigbee2mqtt/single");

        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", "[]");
        connection.Unsubscribed.Should().Contain("zigbee2mqtt/room/lamp").And.Contain("zigbee2mqtt/room/lamp/availability");
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);
        connection.Subscriptions.Count(s => s.TopicFilter == "zigbee2mqtt/room/lamp").Should().Be(1);
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task RefusedSlashSubscription_DoesNotBlockOtherNamesAndRetriesNextSnapshot()
    {
        var (plugin, connection, _) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        connection.RefuseFilter = "zigbee2mqtt/a/one";
        const string snapshot = """[{"friendly_name":"a/one"},{"friendly_name":"b/two"}]""";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);

        connection.Subscriptions.Should().Contain(s => s.TopicFilter == "zigbee2mqtt/b/two")
            .And.Contain(s => s.TopicFilter == "zigbee2mqtt/b/two/availability");
        connection.Subscriptions.Should().NotContain(s => s.TopicFilter == "zigbee2mqtt/a/one/availability");
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", snapshot);
        connection.Subscriptions.Should().Contain(s => s.TopicFilter == "zigbee2mqtt/a/one")
            .And.Contain(s => s.TopicFilter == "zigbee2mqtt/a/one/availability");
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task UnsafeSlashNamesAreSkippedAndAvailabilitySuffixNameIsDeliveredOnce()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", """[{"friendly_name":"bad/+"},{"friendly_name":"bad/#"},{"friendly_name":"bad/\u0000x"},{"friendly_name":"   "},{"friendly_name":"room/availability"}]""");

        connection.Subscriptions.Should().NotContain(s => s.TopicFilter.Contains("bad/", StringComparison.Ordinal));
        connection.Subscriptions.Count(s => s.TopicFilter == "zigbee2mqtt/room/availability").Should().Be(0);
        await connection.DeliverAsync("zigbee2mqtt/room/availability", "{}");
        StateDeliveries(events, "room/availability").Should().Be(1);
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task BareBridgeTopic_IsExcludedFromUnlistedDeviceFallback()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge", "{}");

        events.ReceivedCalls().Should().NotContain(call => call.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync));
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task UnlistedStateTopic_TrimsDeviceNameBeforeRouting()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/ lamp ", "{}");

        StateDeliveries(events, "lamp").Should().Be(1);
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task UnlistedAvailability_ExcludesBridgeButRoutesOrdinaryDevice()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/ bridge/availability", "online");
        await connection.DeliverAsync("zigbee2mqtt/lamp/availability", "online");

        await events.DidNotReceive().DeviceAvailabilityChangedAsync("bridge", Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await events.Received(1).DeviceAvailabilityChangedAsync("lamp", true, Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    private static int StateDeliveries(IDeviceEventSink events, string sourceId) => events.ReceivedCalls().Count(call =>
        call.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync) &&
        string.Equals(call.GetArguments()[0] as string, sourceId, StringComparison.Ordinal));

    [Fact]
    public async Task BridgeAndCommandTopics_AreNotTreatedAsDeviceMessages()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", "[]");
        await connection.DeliverAsync("zigbee2mqtt/bridge/state", "online");
        await connection.DeliverAsync("zigbee2mqtt/a/b/c/set", "{}");
        await connection.DeliverAsync("zigbee2mqtt/a/b/c/get", "{}");

        events.ReceivedCalls().Should().NotContain(call => call.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync));
        await events.DidNotReceive().DeviceAvailabilityChangedAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task SlashFriendlyName_DoesNotCaptureShorterFriendlyNameAvailability()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", """
            [
              {"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"test","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}},
              {"ieee_address":"0x02","friendly_name":"kitchen/lamp","type":"EndDevice","definition":{"model":"test","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}
            ]
            """);

        await connection.DeliverAsync("zigbee2mqtt/kitchen/lamp", "{}");
        await connection.DeliverAsync("zigbee2mqtt/kitchen/lamp/availability", "online");

        StateDeliveries(events, "0x02").Should().Be(1);
        await events.Received(1).DeviceAvailabilityChangedAsync("0x02", true, Arg.Any<CancellationToken>());
        StateDeliveries(events, "lamp").Should().Be(0);
        await events.DidNotReceive().DeviceAvailabilityChangedAsync("lamp", Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task RenamedDiscoveredDevices_ReportByIeee_AndOldNameFallsBack()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", """[{"ieee_address":"0x10","friendly_name":"old_name","type":"EndDevice","definition":{"model":"test","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}},{"ieee_address":"0x20","friendly_name":"button","type":"EndDevice","definition":{"model":"test","exposes":[{"type":"enum","name":"action","property":"action","access":1,"values":["scene_1"]}]}}]""");
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", """[{"ieee_address":"0x10","friendly_name":"new_name","type":"EndDevice","definition":{"model":"test","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}},{"ieee_address":"0x20","friendly_name":"button","type":"EndDevice","definition":{"model":"test","exposes":[{"type":"enum","name":"action","property":"action","access":1,"values":["scene_1"]}]}}]""");

        await connection.DeliverAsync("zigbee2mqtt/new_name", "{}");
        await connection.DeliverAsync("zigbee2mqtt/new_name", "ON");
        await connection.DeliverAsync("zigbee2mqtt/0x10/availability", "online");
        await connection.DeliverAsync("zigbee2mqtt/new_name/availability", "online");
        await connection.DeliverAsync("zigbee2mqtt/button", """{"action":"scene_1"}""");
        await connection.DeliverAsync("zigbee2mqtt/old_name", "{}");

        StateDeliveries(events, "0x10").Should().Be(2);
        events.ReceivedCalls().Should().Contain(call =>
            call.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync) &&
            call.GetArguments()[0] as string == "0x10" && call.GetArguments()[1] as string == "ON");
        events.ReceivedCalls().Any(call =>
            call.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync) &&
            call.GetArguments()[1] is CanonicalDevice canonical && canonical.SourceId == "0x10").Should().BeTrue();
        StateDeliveries(events, "old_name").Should().Be(1);
        await events.Received(2).DeviceAvailabilityChangedAsync("0x10", true, Arg.Any<CancellationToken>());
        await events.Received(1).DeviceEventOccurredAsync("0x20", Arg.Any<Reeve.Contracts.DeviceEventOccurredEvent>(), Arg.Any<string?>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task FriendlyNameEqualToAnotherIeee_DoesNotRemoveIeeeCommandRecord()
    {
        var (plugin, connection, _) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", """
            [
            {"ieee_address":"0x02","friendly_name":"lamp","type":"EndDevice","definition":{"model":"test","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}},
            {"ieee_address":"0x01","friendly_name":"0x02","type":"EndDevice","definition":{"model":"old","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}
            ]
            """);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", """
            [
            {"ieee_address":"0x02","friendly_name":"lamp","type":"EndDevice","definition":{"model":"test","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}},
            {"ieee_address":"0x01","friendly_name":"0x02","type":"EndDevice","definition":{"model":"new","exposes":[{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}]}}
            ]
            """);

        var command = DeviceCommand.Single(DeviceType.Switch, DeviceCommandValue.Toggle("switch.channels[1].isOn", true));
        Func<Task> send = () => plugin.SendDeviceCommandAsync("0x02", command, CancellationToken.None);
        await send.Should().NotThrowAsync();
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task UnknownNameBeforeDiscovery_FallsBackToFriendlyName()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/not_seen_yet", "{}");
        StateDeliveries(events, "not_seen_yet").Should().Be(1);
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_OnAMultiReplicaDeployment_StaysBroadcastByDefault()
    {
        var (plugin, connection, _) = CreatePlugin();

        await plugin.StartAsync(CancellationToken.None);

        connection.Subscriptions.Should().NotBeEmpty().And.OnlyContain(s => s.ConsumeMode == MqttConsumeMode.Broadcast);

        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task SendDeviceCommandAsync_PublishesToSetTopic_AtLeastOnce()
    {
        var (plugin, connection, _) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);

        const string payload = """{"state":"ON","brightness":128}""";
        await plugin.SendDeviceCommandAsync("kitchen_light", "state", payload, CancellationToken.None);

        connection.Published.Should().ContainSingle();
        var msg = connection.Published[0];
        msg.Topic.Should().Be("zigbee2mqtt/kitchen_light/set");
        msg.Payload.Should().Be(payload);
        msg.Reliability.Should().Be(MqttReliability.AtLeastOnce);
        msg.ExpirySeconds.Should().Be(60);

        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task PublishSetAsync_WhenConnectionNotConnected_ThrowsMqttNotConnected()
    {
        var (plugin, connection, _) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        connection.IsConnected = false;

        await FluentActions
            .Awaiting(() => plugin.SendDeviceCommandAsync("kitchen_light", "state", "{}", CancellationToken.None))
            .Should().ThrowAsync<MqttNotConnectedException>();

        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task TriggerResyncAsync_UnsubscribesThenResubscribesBridgeDevices()
    {
        var (plugin, connection, _) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        var subsAfterStart = connection.Subscriptions.Count;

        await plugin.TriggerResyncAsync(CancellationToken.None);

        connection.Unsubscribed.Should().ContainSingle().Which.Should().Be("zigbee2mqtt/bridge/devices");
        connection.Subscriptions.Should().HaveCount(subsAfterStart);
        var resub = connection.Subscriptions.Last();
        resub.TopicFilter.Should().Be("zigbee2mqtt/bridge/devices");
        resub.ConsumeMode.Should().Be(MqttConsumeMode.Broadcast);
        resub.Reliability.Should().Be(MqttReliability.AtLeastOnce);

        await plugin.DisposeAsync();
    }


    [Fact]
    public async Task StartAsync_WithTlsAndMqtt5_PassesThemOntoTheConnectionOptions()
    {
        var (plugin, _, _) = CreatePlugin(useTls: "true", useMqtt5: "true", port: null);

        await plugin.StartAsync(CancellationToken.None);

        var captured = CapturedOptionsOf(plugin);
        captured.UseTls.Should().BeTrue();
        captured.UseMqtt5.Should().BeTrue();

        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_DefaultsTransportFlagsOff()
    {
        var (plugin, _, _) = CreatePlugin();

        await plugin.StartAsync(CancellationToken.None);

        var captured = CapturedOptionsOf(plugin);
        captured.UseTls.Should().BeFalse();
        captured.UseMqtt5.Should().BeFalse();

        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_NoPort_WithTls_DefaultsPortTo8883()
    {
        var (plugin, _, _) = CreatePlugin(port: null, useTls: "true");

        await plugin.StartAsync(CancellationToken.None);

        CapturedOptionsOf(plugin).Port.Should().Be(8883, "TLS defaults the broker port to 8883 when none is set");

        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_NoPort_WithoutTls_DefaultsPortTo1883()
    {
        var (plugin, _, _) = CreatePlugin(port: null);

        await plugin.StartAsync(CancellationToken.None);

        CapturedOptionsOf(plugin).Port.Should().Be(1883, "plain TCP defaults the broker port to 1883 when none is set");

        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_ExplicitPort_WinsOverTlsDefault()
    {
        var (plugin, _, _) = CreatePlugin(port: "12345", useTls: "true");

        await plugin.StartAsync(CancellationToken.None);

        CapturedOptionsOf(plugin).Port.Should().Be(12345, "an explicit Port always wins regardless of UseTls");

        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task SendDeviceCommandAsync_WithConfiguredCommandExpiry_SetsItOnTheSetPublish()
    {
        var (plugin, connection, _) = CreatePlugin(commandExpirySeconds: "30");
        await plugin.StartAsync(CancellationToken.None);

        await plugin.SendDeviceCommandAsync("kitchen_light", "state", """{"state":"ON"}""", CancellationToken.None);

        connection.Published.Should().ContainSingle();
        connection.Published[0].ExpirySeconds.Should().Be(30, "the /set publish carries the configured command expiry");

        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task SendDeviceCommandAsync_WithCommandExpiryZero_SetsNoExpiry()
    {
        var (plugin, connection, _) = CreatePlugin(commandExpirySeconds: "0");
        await plugin.StartAsync(CancellationToken.None);

        await plugin.SendDeviceCommandAsync("kitchen_light", "state", """{"state":"ON"}""", CancellationToken.None);

        connection.Published.Should().ContainSingle();
        connection.Published[0].ExpirySeconds.Should().BeNull("CommandExpirySeconds=0 means no message-expiry");

        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task RetainedButtonAction_IsNotReplayedAsAFreshPress()
    {
        var (plugin, connection, events) = CreatePlugin();
        await plugin.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", """[{"ieee_address":"0x20","friendly_name":"button","type":"EndDevice","definition":{"model":"test","exposes":[{"type":"enum","name":"action","property":"action","access":1,"values":["single"]}]}}]""");

        await connection.DeliverAsync("zigbee2mqtt/button", """{"action":"single"}""", retain: true);
        await events.DidNotReceive().DeviceEventOccurredAsync(Arg.Any<string>(), Arg.Any<Reeve.Contracts.DeviceEventOccurredEvent>(), Arg.Any<string?>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());

        await connection.DeliverAsync("zigbee2mqtt/button", """{"action":"single"}""");
        await events.Received(1).DeviceEventOccurredAsync("0x20", Arg.Any<Reeve.Contracts.DeviceEventOccurredEvent>(), Arg.Any<string?>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task DeviceMissingPastGrace_IsRemovedWithoutAnotherSnapshot()
    {
        var clock = new ManualClock();
        var (plugin, connection, events) = CreatePlugin(timeProvider: clock, leaseProbeInterval: TimeSpan.FromMilliseconds(20));
        await plugin.StartAsync(CancellationToken.None);
        const string both = """[{"ieee_address":"0x01","friendly_name":"lamp","type":"EndDevice","definition":{"model":"one","exposes":[]}},{"ieee_address":"0x02","friendly_name":"plug","type":"EndDevice","definition":{"model":"two","exposes":[]}}]""";
        const string plugOnly = """[{"ieee_address":"0x02","friendly_name":"plug","type":"EndDevice","definition":{"model":"two","exposes":[]}}]""";
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", both);
        await connection.DeliverAsync("zigbee2mqtt/bridge/devices", plugOnly);

        clock.Now += TimeSpan.FromMinutes(11);

        await Eventually.HoldsAsync(
            () => events.ReceivedCalls().Any(call => call.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceRemovedAsync)),
            "the grace period runs out on the holder's own clock, not on the bridge's next snapshot");
        await events.Received(1).DeviceRemovedAsync("0x01", Arg.Any<CancellationToken>());
        await events.DidNotReceive().DeviceRemovedAsync("0x02", Arg.Any<CancellationToken>());
        await plugin.DisposeAsync();
    }
}
