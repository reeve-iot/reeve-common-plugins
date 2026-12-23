using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class AvailabilityModeTests
{
    private const string Own = "hass/switch/ac/availability";
    private const string Bridge = "hass/status";

    [Fact]
    public async Task The_status_of_the_bridge_takes_every_device_offline_and_back()
    {
        var harness = await StartAsync(Config("ac", "latest"), Config("tv", "latest"));
        await ReceiveAsync(harness, (Own, "online"), (Bridge, "offline"), (Bridge, "online"));

        harness.Availability.Should().Equal(("ac", true), ("ac", false), ("tv", false), ("ac", true), ("tv", true));
    }

    [Fact]
    public async Task Without_a_mode_the_latest_message_counts()
    {
        var harness = await StartAsync(Config("ac", mode: null));
        await ReceiveAsync(harness, (Own, "offline"), (Bridge, "online"));

        harness.Availability.Should().Equal(("ac", false), ("ac", true));
    }

    [Fact]
    public async Task In_mode_all_one_offline_topic_keeps_the_device_offline()
    {
        var harness = await StartAsync(Config("ac", "all"));
        await ReceiveAsync(harness, (Own, "online"), (Bridge, "online"), (Own, "offline"), (Bridge, "online"));

        harness.Availability.Should().Equal(("ac", true), ("ac", false), ("ac", false));
    }

    [Fact]
    public async Task In_mode_any_one_online_topic_keeps_the_device_online()
    {
        var harness = await StartAsync(Config("ac", "any"));
        await ReceiveAsync(harness, (Own, "offline"), (Bridge, "online"), (Own, "offline"), (Bridge, "offline"));

        harness.Availability.Should().Equal(("ac", true), ("ac", true), ("ac", false));
    }

    [Fact]
    public async Task Each_topic_uses_its_own_payloads_and_template()
    {
        var harness = await StartAsync("""
            {"uniq_id":"ac","stat_t":"ac/state","cmd_t":"ac/set","avty_mode":"all",
             "avty":[{"t":"ac/lwt","pl_avail":"up","pl_not_avail":"down"},{"t":"gw/state","val_tpl":"{{ value_json.state }}"}]}
            """);
        await ReceiveAsync(harness, ("ac/lwt", "up"), ("gw/state", """{"state":"online"}"""), ("ac/lwt", "down"));

        harness.Availability.Should().Equal(("ac", true), ("ac", false));
    }

    [Fact]
    public async Task A_topic_that_carries_availability_and_state_is_read_for_both()
    {
        var harness = await StartAsync("""
            {"uniq_id":"ac","stat_t":"ac/tele","val_tpl":"{{ value_json.power }}","cmd_t":"ac/set",
             "avty":[{"t":"ac/lwt"},{"t":"ac/tele","val_tpl":"{{ value_json.link }}"}]}
            """);
        await ReceiveAsync(harness, ("ac/tele", """{"power":"ON","link":"online"}"""));

        harness.Availability.Should().Equal(("ac", true));
        harness.LatestState("ac").Should().BeOfType<SwitchDevice>().Which.Channels.Single().IsOn.Should().BeTrue();
    }

    [Fact]
    public async Task Removing_one_component_keeps_the_availability_of_the_others()
    {
        var harness = await StartAsync();
        await ReceiveAsync(harness,
            ("homeassistant/sensor/t/config", Reading("t", "temperature")),
            ("homeassistant/sensor/h/config", Reading("h", "humidity")),
            ("homeassistant/sensor/t/config", ""),
            ("node/online", "offline"));

        harness.Availability.Should().Equal(("node", false));
    }

    private static string Reading(string id, string deviceClass) =>
        $$$"""{"uniq_id":"{{{id}}}","stat_t":"node/{{{id}}}","dev_cla":"{{{deviceClass}}}","avty_t":"node/online","dev":{"ids":["node"]}}""";

    private static string Config(string id, string? mode) => $$"""
        {"~":"hass/switch/{{id}}","uniq_id":"{{id}}","stat_t":"~/state","cmd_t":"~/set",{{(mode is null ? "" : $"\"avty_mode\":\"{mode}\",")}}
         "avty":[{"t":"~/availability"},{"t":"hass/status","pl_avail":"online","pl_not_avail":"offline"}]}
        """;

    private static async Task<PluginHarness> StartAsync(params string[] configs)
    {
        var harness = await PluginHarness.StartAsync();
        for (var i = 0; i < configs.Length; i++)
            await ReceiveAsync(harness, ($"homeassistant/switch/s{i}/config", configs[i]));
        return harness;
    }

    private static async Task ReceiveAsync(PluginHarness harness, params (string Topic, string Payload)[] messages)
    {
        foreach (var (topic, payload) in messages)
            await harness.Plugin.ProcessMessageAsync(topic, payload, retained: false, default);
    }
}
