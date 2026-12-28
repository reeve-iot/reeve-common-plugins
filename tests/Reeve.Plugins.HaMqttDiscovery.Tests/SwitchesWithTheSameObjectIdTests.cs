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
        var raw = harness.RawStates[^1].Raw!;
        JsonDocument.Parse(raw).RootElement.GetProperty("state").GetString().Should().Be("ON");
        JsonDocument.Parse(raw).RootElement.GetProperty("state_l2").GetString().Should().Be("OFF");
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
    public async Task A_device_config_still_replaces_the_single_topic_with_the_same_object_id()
    {
        var harness = await StartAsync(("left", "u-left"));

        await harness.Plugin.ProcessMessageAsync("homeassistant/device/left/config",
            """{"dev":{"ids":"board"},"cmps":{"relay":{"p":"switch","uniq_id":"u-new","stat_t":"box/state","cmd_t":"box/set"}}}""", retained: false, default);

        Channels(harness.Discovered[^1]).Keys.Should().Equal("u-new");
    }
}
