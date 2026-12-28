using System.Text.Json;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Shared.Mqtt;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class DiscoveryTopicMoveTests
{
    private const string DeviceTopic = "homeassistant/device/relay/config";

    private const string Marker = """{"migrate_discovery":true}""";

    private static readonly string[] OnlyFirst = ["a"];

    private static readonly string[] Both = ["a", "b"];

    private static string SingleTopic(string id) => $"homeassistant/switch/relay/{id}/config";

    private static string Single(string id) => JsonSerializer.Serialize(new
    {
        unique_id = id, state_topic = $"single/{id}/state", command_topic = $"single/{id}/set",
        device = new { identifiers = new[] { "relay" }, name = "Relay" }
    });

    private static string Device(params string[] ids) => DeviceOf(ids.Select(id => (id, id)).ToArray());

    private static string DeviceOf(params (string ComponentId, string UniqueId)[] components) => JsonSerializer.Serialize(new
    {
        dev = new { ids = "relay", name = "Relay" },
        o = new { name = "fw" },
        cmps = components.ToDictionary(component => component.ComponentId, component => new
        {
            p = "switch", uniq_id = component.UniqueId,
            stat_t = $"box/{component.UniqueId}/state", cmd_t = $"box/{component.UniqueId}/set"
        })
    });

    private static HashSet<string> Channels(TypedDiscoveredDevice device) =>
        ((DiscoveredSwitchDevice)device).Channels.Select(channel => channel.SourceId!).ToHashSet();

    private static Task SendAsync(HaMqttDiscoveryPlugin plugin, string topic, string payload, bool retained = false) =>
        plugin.ProcessMessageAsync(topic, payload, retained, default);

    private static async Task<string> CommandTopicOfFirstChannelAsync(PluginHarness harness)
    {
        await harness.Plugin.SendDeviceCommandAsync("relay", "set", """{"state":"ON"}""", default);
        return harness.Published[^1].Topic;
    }

    private static async Task<PluginHarness> StartWithSinglesAsync()
    {
        var harness = await PluginHarness.StartAsync();
        foreach (var id in Both) await SendAsync(harness.Plugin, SingleTopic(id), Single(id));
        return harness;
    }

    private static void ShouldHaveKeptBothChannels(PluginHarness harness)
    {
        harness.Removed.Should().BeEmpty();
        harness.Discovered.Should().OnlyContain(device => device.SourceId == "relay");
        Channels(harness.Discovered[^1]).Should().BeEquivalentTo(Both);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Emptying_the_single_topics_after_a_move_to_a_device_config_keeps_the_device(bool withMarker)
    {
        var harness = await StartWithSinglesAsync();

        if (withMarker)
            foreach (var id in Both) await SendAsync(harness.Plugin, SingleTopic(id), Marker);
        await SendAsync(harness.Plugin, DeviceTopic, Device(Both));
        var published = harness.Discovered.Count;
        foreach (var id in Both) await SendAsync(harness.Plugin, SingleTopic(id), string.Empty);

        ShouldHaveKeptBothChannels(harness);
        harness.Discovered.Count.Should().Be(published, "the device config still describes the same device");
        (await CommandTopicOfFirstChannelAsync(harness)).Should().Be("box/a/set");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Emptying_the_device_topic_after_a_move_back_to_single_topics_keeps_the_device(bool withMarker)
    {
        var harness = await PluginHarness.StartAsync();
        await SendAsync(harness.Plugin, DeviceTopic, Device(Both));

        if (withMarker) await SendAsync(harness.Plugin, DeviceTopic, Marker);
        foreach (var id in Both) await SendAsync(harness.Plugin, SingleTopic(id), Single(id));
        await SendAsync(harness.Plugin, DeviceTopic, string.Empty);

        ShouldHaveKeptBothChannels(harness);
        (await CommandTopicOfFirstChannelAsync(harness)).Should().Be("single/a/set");
        await harness.Connection.Received().SubscribeAsync(
            Arg.Is<MqttSubscription>(subscription => subscription.TopicFilter == "single/a/state"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Emptying_the_single_topics_between_the_marker_and_the_device_config_keeps_the_device()
    {
        var harness = await StartWithSinglesAsync();

        foreach (var id in Both) await SendAsync(harness.Plugin, SingleTopic(id), Marker);
        foreach (var id in Both) await SendAsync(harness.Plugin, SingleTopic(id), string.Empty);
        await SendAsync(harness.Plugin, DeviceTopic, Device(Both));

        ShouldHaveKeptBothChannels(harness);
        (await CommandTopicOfFirstChannelAsync(harness)).Should().Be("box/a/set");
    }

    [Theory]
    [InlineData(Marker)]
    [InlineData("""{"migr_discvry":true}""")]
    public async Task A_marker_on_a_topic_that_described_nothing_is_no_component(string marker)
    {
        var harness = await PluginHarness.StartAsync();

        await SendAsync(harness.Plugin, SingleTopic("a"), marker);
        await SendAsync(harness.Plugin, DeviceTopic, marker);

        harness.Discovered.Should().BeEmpty();
        harness.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_device_config_describes_a_component_that_a_single_topic_describes_too(bool deviceConfigFirst)
    {
        var harness = await PluginHarness.StartAsync();

        if (deviceConfigFirst) await SendAsync(harness.Plugin, DeviceTopic, Device("a"));
        await SendAsync(harness.Plugin, SingleTopic("a"), Single("a"));
        if (!deviceConfigFirst) await SendAsync(harness.Plugin, DeviceTopic, Device("a"));

        Channels(harness.Discovered[^1]).Should().BeEquivalentTo(OnlyFirst);
        (await CommandTopicOfFirstChannelAsync(harness)).Should().Be("box/a/set");
    }

    [Fact]
    public async Task A_component_the_device_config_drops_is_carried_on_by_its_single_topic()
    {
        var harness = await StartWithSinglesAsync();
        await SendAsync(harness.Plugin, DeviceTopic, Device(Both));

        await SendAsync(harness.Plugin, DeviceTopic, Device("b"));

        ShouldHaveKeptBothChannels(harness);
        (await CommandTopicOfFirstChannelAsync(harness)).Should().Be("single/a/set");
    }

    [Fact]
    public async Task A_device_is_removed_once_every_topic_that_describes_it_is_empty()
    {
        var harness = await StartWithSinglesAsync();
        await SendAsync(harness.Plugin, DeviceTopic, Device(Both));

        await SendAsync(harness.Plugin, DeviceTopic, string.Empty);
        foreach (var id in Both)
        {
            harness.Removed.Should().BeEmpty();
            await SendAsync(harness.Plugin, SingleTopic(id), string.Empty);
        }

        harness.Removed.Should().Equal("relay");
    }

    [Fact]
    public async Task Single_topics_that_share_a_unique_id_carry_on_for_each_other()
    {
        var harness = await PluginHarness.StartAsync();
        await SendAsync(harness.Plugin, SingleTopic("old"), Single("a"));
        await SendAsync(harness.Plugin, SingleTopic("new"), Single("a"));

        await SendAsync(harness.Plugin, SingleTopic("new"), string.Empty);

        harness.Removed.Should().BeEmpty();
        Channels(harness.Discovered[^1]).Should().BeEquivalentTo(OnlyFirst);
        await SendAsync(harness.Plugin, SingleTopic("old"), string.Empty);
        harness.Removed.Should().Equal("relay");
    }

    [Fact]
    public async Task The_single_topic_received_last_carries_on_when_the_device_config_goes()
    {
        var harness = await PluginHarness.StartAsync();
        foreach (var node in new[] { "first", "second", "third" })
            await SendAsync(harness.Plugin, SingleTopic(node), Single("a").Replace("single/a/set", $"{node}/set", StringComparison.Ordinal));
        await SendAsync(harness.Plugin, DeviceTopic, Device("a"));

        await SendAsync(harness.Plugin, DeviceTopic, string.Empty);

        (await CommandTopicOfFirstChannelAsync(harness)).Should().Be("third/set");
    }

    [Fact]
    public async Task A_component_that_changes_its_id_within_the_device_config_keeps_the_device()
    {
        var harness = await PluginHarness.StartAsync();
        await SendAsync(harness.Plugin, DeviceTopic, DeviceOf(("before", "a")));

        await SendAsync(harness.Plugin, DeviceTopic, DeviceOf(("after", "a")));

        harness.Removed.Should().BeEmpty();
        Channels(harness.Discovered[^1]).Should().BeEquivalentTo(OnlyFirst);
        (await CommandTopicOfFirstChannelAsync(harness)).Should().Be("box/a/set");
    }

    [Fact]
    public async Task Device_topics_that_differ_only_in_where_the_node_id_ends_are_kept_apart()
    {
        var harness = await PluginHarness.StartAsync();
        await SendAsync(harness.Plugin, "homeassistant/device/hall_relay/config", Device("a"));
        await SendAsync(harness.Plugin, "homeassistant/device/hall/relay/config", Device("a"));

        await SendAsync(harness.Plugin, "homeassistant/device/hall/relay/config", string.Empty);

        harness.Removed.Should().BeEmpty();
        Channels(harness.Discovered[^1]).Should().BeEquivalentTo(OnlyFirst);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public Task A_move_while_the_configs_settle_keeps_the_device(bool withMarker, bool deviceConfigFirst) => Task.Run(async () =>
    {
        var clock = new ManualTimeProvider();
        var sink = Substitute.For<IDeviceEventSink>();
        var discovered = DiscoveryRecorder.AttachTo(sink);
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(),
            new Dictionary<string, string> { ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "2" },
            LoneReplica.Host(sink, new RecordingSettings()), clock);

        foreach (var id in Both) await SendAsync(plugin, SingleTopic(id), Single(id), retained: true);
        if (deviceConfigFirst) await SendAsync(plugin, DeviceTopic, Device(Both), retained: true);
        if (withMarker)
            foreach (var id in Both) await SendAsync(plugin, SingleTopic(id), Marker);
        foreach (var id in Both) await SendAsync(plugin, SingleTopic(id), string.Empty);
        if (!deviceConfigFirst) await SendAsync(plugin, DeviceTopic, Device(Both), retained: true);
        clock.Advance(TimeSpan.FromSeconds(2));
        await discovered.WhenCountAsync(1);

        Channels(discovered.Devices[0]).Should().BeEquivalentTo(Both);
        await sink.DidNotReceive().DeviceRemovedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    });

    [Fact]
    public Task Emptying_one_topic_while_the_config_of_another_settles_keeps_the_device() => Task.Run(async () =>
    {
        var clock = new ManualTimeProvider();
        var sink = Substitute.For<IDeviceEventSink>();
        var discovered = DiscoveryRecorder.AttachTo(sink);
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(),
            new Dictionary<string, string> { ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "2" },
            LoneReplica.Host(sink, new RecordingSettings()), clock);
        await SendAsync(plugin, SingleTopic("a"), Single("a"));

        await SendAsync(plugin, DeviceTopic, Device(Both), retained: true);
        await SendAsync(plugin, SingleTopic("a"), string.Empty);
        clock.Advance(TimeSpan.FromSeconds(2));
        await discovered.WhenCountAsync(2);

        Channels(discovered.Devices[1]).Should().BeEquivalentTo(Both);
        await sink.DidNotReceive().DeviceRemovedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    });

    [Fact]
    public Task A_marker_while_the_configs_settle_keeps_the_device_when_its_other_configs_are_emptied() => Task.Run(async () =>
    {
        var clock = new ManualTimeProvider();
        var sink = Substitute.For<IDeviceEventSink>();
        var discovered = DiscoveryRecorder.AttachTo(sink);
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(),
            new Dictionary<string, string> { ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "2" },
            LoneReplica.Host(sink, new RecordingSettings()), clock);
        foreach (var id in Both) await SendAsync(plugin, SingleTopic(id), Single(id), retained: true);

        await SendAsync(plugin, SingleTopic("a"), Marker);
        await SendAsync(plugin, SingleTopic("b"), string.Empty);
        await SendAsync(plugin, "homeassistant/sensor/probe/config",
            """{"unique_id":"probe","state_topic":"probe/state","device":{"identifiers":["probe"],"name":"Probe"}}""", retained: true);
        clock.Advance(TimeSpan.FromSeconds(2));
        await discovered.WhenCountAsync(1);
        await SendAsync(plugin, DeviceTopic, Device("a"));

        await sink.DidNotReceive().DeviceRemovedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await SendAsync(plugin, DeviceTopic, string.Empty);
        await sink.Received(1).DeviceRemovedAsync("relay", Arg.Any<CancellationToken>());
    });
}
