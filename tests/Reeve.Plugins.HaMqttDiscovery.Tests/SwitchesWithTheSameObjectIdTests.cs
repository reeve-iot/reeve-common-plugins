using System.Text.Json;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class SwitchesWithTheSameObjectIdTests
{
    private static string Topic(string node) => $"homeassistant/switch/{node}/relay/config";

    private static string Switch(string node, string? uniqueId) => JsonSerializer.Serialize(new
    {
        unique_id = uniqueId, state_topic = $"{node}/state", command_topic = $"{node}/set",
        device = new { identifiers = new[] { "board" }, name = "Board" }
    });

    private static Dictionary<string, string> Channels(TypedDiscoveredDevice device) =>
        ((DiscoveredSwitchDevice)device).Channels.ToDictionary(channel => channel.SourceId!, channel => channel.StateKey);

    private static async Task<PluginHarness> StartAsync(params (string Node, string? UniqueId)[] switches)
    {
        var harness = await PluginHarness.StartAsync();
        foreach (var (node, uniqueId) in switches)
            await harness.Plugin.ProcessMessageAsync(Topic(node), Switch(node, uniqueId), retained: false, default);
        return harness;
    }

    private static async Task<string> CommandTopicAsync(PluginHarness harness, string stateKey)
    {
        await harness.Plugin.SendDeviceCommandAsync("board", "set", $$"""{"{{stateKey}}":"ON"}""", default);
        return harness.Published[^1].Topic;
    }

    [Fact]
    public async Task Each_is_a_channel_with_its_own_topics()
    {
        var harness = await StartAsync(("left", "u-left"), ("right", "u-right"));

        Channels(harness.Discovered[^1]).Should().BeEquivalentTo(new Dictionary<string, string> { ["u-left"] = "state", ["u-right"] = "state_l2" });
        (await CommandTopicAsync(harness, "state")).Should().Be("left/set");
        (await CommandTopicAsync(harness, "state_l2")).Should().Be("right/set");
        await harness.Plugin.ProcessMessageAsync("left/state", "ON", retained: false, default);
        await harness.Plugin.ProcessMessageAsync("right/state", "OFF", retained: false, default);
        var state = JsonElement.Parse(harness.RawStates[^1].Raw!);
        state.GetProperty("state").GetString().Should().Be("ON");
        state.GetProperty("state_l2").GetString().Should().Be("OFF");
    }

    [Fact]
    public async Task Removing_one_leaves_the_other_with_its_number_and_topics()
    {
        var harness = await StartAsync(("left", "u-left"), ("right", "u-right"));

        await harness.Plugin.ProcessMessageAsync(Topic("left"), string.Empty, retained: false, default);

        Channels(harness.Discovered[^1]).Should().BeEquivalentTo(new Dictionary<string, string> { ["u-right"] = "state_l2" });
        (await CommandTopicAsync(harness, "state_l2")).Should().Be("right/set");
        harness.Removed.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"board":{"u-right":1}}""", "state_l2", "state")]
    [InlineData("""{"board":{"u-left":1,"u-right":2}}""", "state", "state_l2")]
    [InlineData("""{"board":{"u-left":2,"u-right":1}}""", "state_l2", "state")]
    public Task The_channel_shown_before_keeps_its_saved_number(string savedMap, string left, string right) => Task.Run(async () =>
    {
        var clock = new ManualTimeProvider();
        var sink = Substitute.For<IDeviceEventSink>();
        var discovered = DiscoveryRecorder.AttachTo(sink);
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(),
            new Dictionary<string, string> { ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "2" },
            LoneReplica.Host(sink, new RecordingSettings { Value = savedMap }), clock);
        await LoneReplica.StartAsync(plugin);

        foreach (var node in new[] { "left", "right" })
            await plugin.ProcessMessageAsync(Topic(node), Switch(node, $"u-{node}"), retained: true, default);
        clock.Advance(TimeSpan.FromSeconds(2));
        await discovered.WhenCountAsync(1);

        Channels(discovered.Devices[^1]).Should().BeEquivalentTo(new Dictionary<string, string> { ["u-left"] = left, ["u-right"] = right });
        await plugin.StopAsync(default);
    });

    [Fact]
    public async Task One_without_a_unique_id_is_still_the_same_component()
    {
        var harness = await StartAsync(("left", null), ("right", "u-right"));

        Channels(harness.Discovered[^1]).Keys.Should().Equal("u-right");
    }

    [Fact]
    public async Task An_old_topic_whose_unique_id_changed_with_the_move_is_a_channel_until_it_is_emptied()
    {
        var harness = await StartAsync(("left", "u-old"));

        await harness.Plugin.ProcessMessageAsync(DeviceTopic, Device(("relay", "u-new")), retained: false, default);
        Channels(harness.Discovered[^1]).Keys.Should().BeEquivalentTo("u-old", "u-new");
        await harness.Plugin.ProcessMessageAsync(Topic("left"), string.Empty, retained: false, default);

        Channels(harness.Discovered[^1]).Keys.Should().Equal("u-new");
    }

    public static TheoryData<bool, bool, bool> Moves()
    {
        var moves = new TheoryData<bool, bool, bool>();
        foreach (var leftFirst in new[] { true, false })
            foreach (var leftKeepsTheName in new[] { true, false })
                foreach (var withMarker in new[] { true, false })
                    moves.Add(leftFirst, leftKeepsTheName, withMarker);
        return moves;
    }

    [Theory]
    [MemberData(nameof(Moves))]
    public async Task Both_move_to_a_device_config_and_back(bool leftFirst, bool leftKeepsTheName, bool withMarker)
    {
        string[] nodes = leftFirst ? ["left", "right"] : ["right", "left"];
        var harness = await StartAsync(nodes.Select(node => (node, (string?)$"u-{node}")).ToArray());
        var numbers = Channels(harness.Discovered[^1]);
        var known = harness.Discovered.Count;

        if (withMarker)
            foreach (var node in nodes) await harness.Plugin.ProcessMessageAsync(Topic(node), Marker, retained: false, default);
        await harness.Plugin.ProcessMessageAsync(DeviceTopic,
            leftKeepsTheName ? Device(("relay", "u-left"), ("relay2", "u-right")) : Device(("relay", "u-right"), ("relay2", "u-left")), retained: false, default);
        foreach (var node in nodes) await harness.Plugin.ProcessMessageAsync(Topic(node), string.Empty, retained: false, default);
        await ShouldBeCommandedAsync(harness, numbers, uniqueId => $"box/{uniqueId}/set");

        if (withMarker) await harness.Plugin.ProcessMessageAsync(DeviceTopic, Marker, retained: false, default);
        foreach (var node in nodes) await harness.Plugin.ProcessMessageAsync(Topic(node), Switch(node, $"u-{node}"), retained: false, default);
        await harness.Plugin.ProcessMessageAsync(DeviceTopic, string.Empty, retained: false, default);
        await ShouldBeCommandedAsync(harness, numbers, uniqueId => $"{uniqueId[2..]}/set");

        harness.Removed.Should().BeEmpty();
        harness.Discovered.Skip(known).Should().OnlyContain(device => ChannelIds(device).SequenceEqual(new[] { "u-left", "u-right" }));
    }

    [Theory]
    [InlineData("relay")]
    [InlineData("other")]
    public async Task Two_switches_that_swap_their_unique_ids_are_never_doubled(string rightObjectId)
    {
        var harness = await StartAsync(("left", "u-left"));
        var right = $"homeassistant/switch/right/{rightObjectId}/config";
        await harness.Plugin.ProcessMessageAsync(right, Switch("right", "u-right"), retained: false, default);
        var numbers = Channels(harness.Discovered[^1]);

        await harness.Plugin.ProcessMessageAsync(Topic("left"), Switch("left", "u-right"), retained: false, default);
        await harness.Plugin.ProcessMessageAsync(right, Switch("right", "u-left"), retained: false, default);

        harness.Discovered.Should().OnlyContain(device => ChannelIds(device).Distinct().Count() == ChannelIds(device).Length);
        await ShouldBeCommandedAsync(harness, numbers, uniqueId => uniqueId == "u-right" ? "left/set" : "right/set");
    }

    [Fact]
    public async Task A_switch_that_takes_the_unique_id_of_another_stays_commandable_when_the_other_goes()
    {
        var harness = await StartAsync(("right", "u-right"), ("left", "u-left"));
        await harness.Plugin.ProcessMessageAsync(Topic("left"), Switch("left", "u-right"), retained: false, default);

        await harness.Plugin.ProcessMessageAsync(Topic("right"), string.Empty, retained: false, default);

        ChannelIds(harness.Discovered[^1]).Should().Equal("u-right");
        (await CommandTopicAsync(harness, Channels(harness.Discovered[^1])["u-right"])).Should().Be("left/set");
    }

    private const string DeviceTopic = "homeassistant/device/board/config";

    private const string Marker = """{"migrate_discovery":true}""";

    private static string Device(params (string Key, string UniqueId)[] switches) => JsonSerializer.Serialize(new
    {
        dev = new { ids = "board", name = "Board" },
        cmps = switches.ToDictionary(item => item.Key, item => new
        {
            p = "switch", uniq_id = item.UniqueId, stat_t = $"box/{item.UniqueId}/state", cmd_t = $"box/{item.UniqueId}/set"
        })
    });

    private static string[] ChannelIds(TypedDiscoveredDevice device) =>
        ((DiscoveredSwitchDevice)device).Channels.Select(channel => channel.SourceId!).Order(StringComparer.Ordinal).ToArray();

    private static async Task ShouldBeCommandedAsync(PluginHarness harness, Dictionary<string, string> numbers, Func<string, string> commandTopic)
    {
        Channels(harness.Discovered[^1]).Should().BeEquivalentTo(numbers);
        foreach (var (uniqueId, stateKey) in numbers)
            (await CommandTopicAsync(harness, stateKey)).Should().Be(commandTopic(uniqueId));
    }
}
