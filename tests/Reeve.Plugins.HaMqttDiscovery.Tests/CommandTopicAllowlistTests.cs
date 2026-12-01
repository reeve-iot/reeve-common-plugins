using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class CommandTopicAllowlistTests
{
    private static Dictionary<string, string> Config(string? allowed)
    {
        var config = LoneReplica.Config();
        if (allowed is not null)
            config["AllowedCommandTopics"] = allowed;
        return config;
    }

    private static string Lamp(string id, string commandTopic, string? brightnessCommandTopic = null) => $$$"""
        {"name":"Lamp","uniq_id":"{{{id}}}","cmd_t":"{{{commandTopic}}}","stat_t":"{{{id}}}/state",
         {{{(brightnessCommandTopic is null ? "" : $"\"bri_cmd_t\":\"{brightnessCommandTopic}\",\"bri_stat_t\":\"{id}/bri\",")}}}
         "dev":{"ids":"{{{id}}}"}}
        """;

    private static DeviceCommand TurnOn() => DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true));

    private static DiscoveredLightDevice Light(PluginHarness harness, string id) =>
        harness.Discovered.Last(d => d.SourceId == id).Should().BeOfType<DiscoveredLightDevice>().Subject;

    [Fact]
    public async Task A_command_topic_that_matches_a_pattern_is_used()
    {
        var harness = await PluginHarness.StartAsync(Config("zigbee2mqtt/+/set"));
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config", Lamp("lamp", "zigbee2mqtt/lamp/set"), retained: false, default);

        await harness.Plugin.SendDeviceCommandAsync("lamp", TurnOn(), default);

        Light(harness, "lamp").State.IsControllable.Should().BeTrue();
        harness.Published.Should().ContainSingle().Which.Topic.Should().Be("zigbee2mqtt/lamp/set");
        harness.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_command_topic_outside_the_allowlist_is_not_offered_and_a_command_publishes_nothing()
    {
        var harness = await PluginHarness.StartAsync(Config("zigbee2mqtt/+/set"));
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config",
            Lamp("lamp", "zigbee2mqtt/bridge/request/permit_join"), retained: false, default);

        var send = () => harness.Plugin.SendDeviceCommandAsync("lamp", TurnOn(), default);
        var sendRaw = () => harness.Plugin.SendDeviceCommandAsync("lamp", "raw", """{"state":"ON"}""", default);

        Light(harness, "lamp").State.IsControllable.Should().BeFalse("the device stays registered, read-only");
        await send.Should().ThrowAsync<Exception>();
        await sendRaw.Should().ThrowAsync<Exception>();
        harness.Published.Should().BeEmpty();
        harness.Warnings.Should().ContainSingle().Which.Should()
            .Contain("command_topic").And.Contain("zigbee2mqtt/bridge/request/permit_join").And.Contain("matches no pattern of AllowedCommandTopics");
    }

    [Fact]
    public async Task Only_the_refused_topic_of_a_component_is_dropped()
    {
        var harness = await PluginHarness.StartAsync(Config("lamp/#"));
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config",
            Lamp("lamp", "lamp/set", brightnessCommandTopic: "elsewhere/bri/set"), retained: false, default);

        var light = Light(harness, "lamp");
        light.State.IsControllable.Should().BeTrue();
        light.Brightness!.IsControllable.Should().BeFalse();
        harness.Warnings.Should().ContainSingle().Which.Should().Contain("brightness_command_topic");
    }

    [Fact]
    public async Task A_component_re_published_with_a_refused_topic_no_longer_takes_commands_on_its_old_one()
    {
        var harness = await PluginHarness.StartAsync(Config("lamp/#"));
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config", Lamp("lamp", "lamp/set"), retained: false, default);
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config", Lamp("lamp", "evil/set"), retained: false, default);

        var send = () => harness.Plugin.SendDeviceCommandAsync("lamp", TurnOn(), default);
        var sendRaw = () => harness.Plugin.SendDeviceCommandAsync("lamp", "raw", """{"state":"ON"}""", default);

        Light(harness, "lamp").State.IsControllable.Should().BeFalse();
        await send.Should().ThrowAsync<Exception>();
        await sendRaw.Should().ThrowAsync<Exception>();
        harness.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task When_the_later_holder_of_a_shared_command_key_goes_the_earlier_route_returns()
    {
        var harness = await PluginHarness.StartAsync(Config("dev/#"));
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/l1/config", """
            {"name":"L1","uniq_id":"l1","cmd_t":"dev/l1/set","stat_t":"dev/l1/state","dev":{"ids":"dev"}}
            """, retained: false, default);
        await harness.Plugin.ProcessMessageAsync("homeassistant/fan/f2/config", """
            {"name":"F2","uniq_id":"f2","cmd_t":"dev/f2/set","stat_t":"dev/f2/state","dev":{"ids":"dev"}}
            """, retained: false, default);

        await harness.Plugin.ProcessMessageAsync("homeassistant/fan/f2/config", "", retained: false, default);
        await harness.Plugin.SendDeviceCommandAsync("dev", TurnOn(), default);

        harness.Published.Should().ContainSingle().Which.Topic.Should().Be("dev/l1/set");
    }

    [Fact]
    public async Task A_command_topic_built_from_the_base_topic_is_checked_after_expansion()
    {
        var harness = await PluginHarness.StartAsync(Config("lamp/#"));
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config", """
            {"name":"Lamp","uniq_id":"lamp","~":"evil","cmd_t":"~/set","stat_t":"lamp/state","dev":{"ids":"lamp"}}
            """, retained: false, default);

        Light(harness, "lamp").State.IsControllable.Should().BeFalse();
        harness.Warnings.Should().ContainSingle().Which.Should().Contain("evil/set");
    }

    [Fact]
    public async Task A_refused_colour_topic_gives_way_to_an_allowed_one_of_another_format()
    {
        var harness = await PluginHarness.StartAsync(Config("lamp/#"));
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config", """
            {"name":"Lamp","uniq_id":"lamp","cmd_t":"lamp/set","stat_t":"lamp/state",
             "hs_cmd_t":"evil/hs","xy_cmd_t":"lamp/xy","dev":{"ids":"lamp"}}
            """, retained: false, default);

        Light(harness, "lamp").Color!.IsControllable.Should().BeTrue();
        harness.Warnings.Should().ContainSingle().Which.Should().Contain("hs_command_topic");
    }

    [Fact]
    public async Task Cover_climate_and_fan_command_topics_are_checked_too()
    {
        var harness = await PluginHarness.StartAsync(Config("ok/#"));
        await harness.Plugin.ProcessMessageAsync("homeassistant/cover/blind/config", """
            {"name":"Blind","uniq_id":"blind","cmd_t":"ok/blind/set","pos_t":"ok/blind/pos","set_pos_t":"evil/pos","dev":{"ids":"blind"}}
            """, retained: false, default);
        await harness.Plugin.ProcessMessageAsync("homeassistant/climate/tstat/config", """
            {"name":"Tstat","uniq_id":"tstat","temp_stat_t":"ok/t","temp_cmd_t":"evil/t","mode_cmd_t":"ok/mode","modes":["off","heat"],"dev":{"ids":"tstat"}}
            """, retained: false, default);
        await harness.Plugin.ProcessMessageAsync("homeassistant/fan/fan/config", """
            {"name":"Fan","uniq_id":"fan","cmd_t":"ok/fan/set","pct_stat_t":"ok/fan/pct","pct_cmd_t":"evil/pct","dev":{"ids":"fan"}}
            """, retained: false, default);

        var cover = harness.Discovered.Last(d => d.SourceId == "blind").Should().BeOfType<DiscoveredCoverDevice>().Subject;
        cover.Position.IsControllable.Should().BeFalse();
        cover.StateControl!.IsControllable.Should().BeTrue();
        var climate = harness.Discovered.Last(d => d.SourceId == "tstat").Should().BeOfType<DiscoveredClimateDevice>().Subject;
        climate.TargetTemperature!.IsControllable.Should().BeFalse();
        climate.Mode!.IsControllable.Should().BeTrue();
        var fan = harness.Discovered.Last(d => d.SourceId == "fan").Should().BeOfType<DiscoveredFanDevice>().Subject;
        fan.State.IsControllable.Should().BeTrue();
        harness.Warnings.Should().HaveCount(3).And.Contain(w => w.Contains("set_position_topic"))
            .And.Contain(w => w.Contains("temperature_command_topic")).And.Contain(w => w.Contains("percentage_command_topic"));
    }

    [Fact]
    public async Task A_refusal_seen_again_is_counted_but_listed_once()
    {
        var harness = await PluginHarness.StartAsync(Config("lamp/#"));
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config", Lamp("lamp", "other/set"), retained: false, default);
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config", Lamp("lamp", "other/set"), retained: false, default);

        var data = await harness.Plugin.CollectAsync(default);

        data["refusedCommandTopicCount"].Should().Be(2L);
        ((string[])data["recentRefusedCommandTopics"]!).Should().ContainSingle();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("*")]
    public async Task By_default_every_ordinary_command_topic_is_used_as_before(string? allowed)
    {
        var harness = await PluginHarness.StartAsync(Config(allowed));
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config", Lamp("lamp", "some/vendor/topic/set"), retained: false, default);

        await harness.Plugin.SendDeviceCommandAsync("lamp", TurnOn(), default);

        harness.Published.Should().ContainSingle().Which.Topic.Should().Be("some/vendor/topic/set");
    }

    [Theory]
    [InlineData("homeassistant/switch/fake/config")]
    [InlineData("homeassistant/status")]
    [InlineData("$SYS/broker/x")]
    public async Task Even_by_default_a_discovery_status_or_dollar_topic_is_never_published_to(string topic)
    {
        var harness = await PluginHarness.StartAsync(Config(null));
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config", Lamp("lamp", topic), retained: false, default);

        var send = () => harness.Plugin.SendDeviceCommandAsync("lamp", TurnOn(), default);

        await send.Should().ThrowAsync<Exception>();
        harness.Published.Should().BeEmpty();
        Light(harness, "lamp").State.IsControllable.Should().BeFalse();
    }

    [Fact]
    public async Task A_lone_comma_refuses_every_command_topic()
    {
        var harness = await PluginHarness.StartAsync(Config(","));
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config", Lamp("lamp", "lamp/set"), retained: false, default);

        Light(harness, "lamp").State.IsControllable.Should().BeFalse();
        harness.Warnings.Should().ContainSingle().Which.Should().Contain("matches no pattern");
    }

    [Fact]
    public async Task A_component_of_a_device_config_is_checked_with_the_inherited_command_topic()
    {
        var harness = await PluginHarness.StartAsync(Config("box/+/set"));
        await harness.Plugin.ProcessMessageAsync("homeassistant/device/box/config", """
            {"dev":{"ids":"box"},"o":{"name":"fw"},"~":"box","cmd_t":"elsewhere/set",
             "cmps":{
               "ok":{"p":"switch","uniq_id":"box_ok","stat_t":"~/ok","cmd_t":"~/ok/set"},
               "bad":{"p":"switch","uniq_id":"box_bad","stat_t":"~/bad"}}}
            """, retained: false, default);

        var channels = harness.Discovered.Last().Should().BeOfType<DiscoveredSwitchDevice>().Subject.Channels;
        channels.Should().HaveCount(2);
        channels.Count(c => c.IsControllable).Should().Be(1);
        harness.Warnings.Should().ContainSingle().Which.Should().Contain("elsewhere/set");
    }

    [Fact]
    public async Task The_log_line_of_a_refused_topic_holds_no_line_break()
    {
        var harness = await PluginHarness.StartAsync(Config("lamp/#"));
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config",
            Lamp("lamp", "evil\\r\\n[HaDiscovery] forged line"), retained: false, default);

        var warning = harness.Warnings.Should().ContainSingle().Subject;
        warning.Should().NotContain("\r").And.NotContain("\n").And.Contain("evil??[HaDiscovery] forged line");
    }

    [Fact]
    public async Task The_diagnostics_show_the_patterns_and_the_refused_topics()
    {
        var harness = await PluginHarness.StartAsync(Config("lamp/#, zigbee2mqtt/+/set"));
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config", Lamp("lamp", "other/set"), retained: false, default);

        var data = await harness.Plugin.CollectAsync(default);

        data["allowedCommandTopics"].Should().BeEquivalentTo(new[] { "lamp/#", "zigbee2mqtt/+/set" });
        data["refusedCommandTopicCount"].Should().Be(1L);
        data["recentRefusedCommandTopics"].Should().BeOfType<string[]>().Which.Should().ContainSingle()
            .Which.Should().Contain("lamp").And.Contain("command_topic other/set").And.Contain("matches no pattern");
    }

    [Fact]
    public async Task The_diagnostics_keep_only_the_most_recent_refusals()
    {
        var harness = await PluginHarness.StartAsync(Config("lamp/#"));
        var total = HaMqttDiscoveryPlugin.MaxRecentRefusedCommandTopics + 5;
        for (var i = 0; i < total; i++)
            await harness.Plugin.ProcessMessageAsync($"homeassistant/light/l{i}/config", Lamp($"l{i}", $"other/{i}"), retained: false, default);

        var data = await harness.Plugin.CollectAsync(default);

        data["refusedCommandTopicCount"].Should().Be((long)total);
        var recent = (string[])data["recentRefusedCommandTopics"]!;
        recent.Should().HaveCount(HaMqttDiscoveryPlugin.MaxRecentRefusedCommandTopics);
        recent[^1].Should().Contain($"other/{total - 1}");
    }

    [Theory]
    [InlineData("cmnd/a+b")]
    [InlineData("a/#/b")]
    public async Task A_malformed_pattern_leaves_the_instance_unconfigured(string allowed)
    {
        var mqtt = Substitute.For<IMqttEgress>();
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(), Config(allowed), LoneReplica.Host(Substitute.For<IDeviceEventSink>(), mqtt: mqtt));

        await plugin.StartAsync(default);
        var health = plugin.GetHealth();

        mqtt.DidNotReceiveWithAnyArgs().CreateMqttConnection(default!);
        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().StartWith("AllowedCommandTopics:");
    }

    [Fact]
    public async Task The_last_check_before_a_publish_refuses_a_topic_outside_the_allowlist()
    {
        var harness = await PluginHarness.StartAsync(Config("lamp/#"));

        harness.Plugin.EnsureCommandTopicsAllowed("lamp", ["lamp/set"]);
        var refuse = () => harness.Plugin.EnsureCommandTopicsAllowed("lamp", ["lamp/set", "other/set"]);

        refuse.Should().Throw<NotSupportedException>().WithMessage("*other/set*nothing was published*");
        harness.Warnings.Should().ContainSingle().Which.Should().Contain("other/set");
    }

    [Fact]
    public void The_schema_offers_the_allowlist_with_the_permissive_default()
    {
        var field = new HaMqttDiscoveryPluginFactory().ConfigurationSchema.Single(f => f.Name == "AllowedCommandTopics");

        field.Required.Should().BeFalse();
        field.DefaultValue.Should().Be("*");
        field.Type.Should().Be(PluginConfigFieldType.Text);
    }
}
