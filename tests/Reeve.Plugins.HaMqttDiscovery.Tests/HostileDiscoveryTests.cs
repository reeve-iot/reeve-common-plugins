using Reeve.Plugins.HaMqttDiscovery.Mqtt;
using System.Diagnostics;
using System.Text;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class HostileDiscoveryTests
{
    [Fact]
    public void A_device_config_whose_components_would_expand_past_the_limit_is_refused()
    {
        var builder = new StringBuilder("""{"dev":{"ids":"big","name":""" + "\"" + new string('x', 10_000) + "\"}" + ""","cmps":{""");
        for (var i = 0; i < 450; i++)
            builder.Append(i == 0 ? "" : ",").Append($$"""
                "c{{i}}":{"p":"sensor","x":1}
                """);
        builder.Append("}}");

        var split = HaDiscoveryPayload.SplitDevice(builder.ToString(), out var refusal);

        split.Should().BeNull();
        refusal.Should().Contain("expand");
    }

    [Fact]
    public void A_device_config_with_too_many_components_is_refused()
    {
        var components = string.Join(",", Enumerable.Range(0, HaDiscoveryPayload.MaxDeviceComponents + 1)
            .Select(i => $$"""
                "c{{i}}":{"p":"sensor"}
                """));

        var split = HaDiscoveryPayload.SplitDevice("""{"dev":{"ids":"many"},"cmps":{""" + components + "}}", out var refusal);

        split.Should().BeNull();
        refusal.Should().Contain("components");
    }

    [Fact]
    public async Task An_oversized_discovery_payload_is_ignored_unparsed()
    {
        var harness = await PluginHarness.StartAsync();
        var payload = """{"name":"Big","stat_t":"big/state","uniq_id":"big","pad":""" + "\"" + new string('x', HaDiscoveryPayload.MaxPayloadChars) + "\"}";

        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/big/config", payload, retained: false, default);

        harness.Discovered.Should().BeEmpty();
        harness.Warnings.Should().ContainSingle(w => w.Contains("over the limit", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_state_topic_with_a_wildcard_is_not_subscribed_to()
    {
        var harness = await PluginHarness.StartAsync();

        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/sniff/config",
            """{"name":"Sniff","stat_t":"#","uniq_id":"sniff","dev_cla":"temperature","unit_of_meas":"°C"}""", retained: false, default);

        harness.Warnings.Should().Contain(w => w.Contains("is not subscribed to", StringComparison.Ordinal));
        await harness.Plugin.ProcessMessageAsync("anything/else", "21", retained: false, default);
    }

    [Theory]
    [InlineData("#", false)]
    [InlineData("a/+/b", false)]
    [InlineData("$SYS/broker/load", false)]
    [InlineData("$share/group/topic", false)]
    [InlineData("homeassistant/lock/front_door/config", false)]
    [InlineData("homeassistant/light/kitchen/state", true)]
    [InlineData("zigbee2mqtt/kitchen", true)]
    public void Only_plain_topics_outside_the_discovery_configs_are_subscribable(string topic, bool expected) =>
        HaDeviceRegistry.IsSubscribableTopic(topic, "homeassistant/").Should().Be(expected);

    [Fact]
    public async Task A_state_topic_cannot_shadow_another_devices_discovery_config()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/evil/config",
            """{"name":"Evil","stat_t":"homeassistant/sensor/real/config","uniq_id":"evil"}""", retained: false, default);

        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/real/config",
            """{"name":"Real","stat_t":"real/state","uniq_id":"real","dev":{"ids":"real_dev","name":"Real"}}""", retained: false, default);

        harness.Discovered.Should().Contain(d => d.SourceId == "real_dev");
    }

    [Theory]
    [InlineData("home/#")]
    [InlineData("home/+")]
    [InlineData("$SYS")]
    public async Task A_discovery_prefix_with_a_wildcard_leaves_the_instance_unconfigured(string prefix)
    {
        var config = LoneReplica.Config();
        config["DiscoveryPrefix"] = prefix;
        var mqtt = Substitute.For<IMqttBroker>();
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(), config, LoneReplica.Host(Substitute.For<IDeviceEventSink>(), mqtt: mqtt));

        await plugin.StartAsync(default);
        var health = plugin.GetHealth();

        mqtt.DidNotReceiveWithAnyArgs().Open(default!);

        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().Contain("DiscoveryPrefix");
    }

    [Fact]
    public void A_component_without_unique_id_does_not_replace_another_without_one()
    {
        var registry = new HaDeviceRegistry();
        registry.AddOrUpdate(new HaComponentConfig
        {
            ComponentType = "sensor", ObjectId = "temperature", StateTopic = "box/temperature",
            DeviceClass = "temperature", UnitOfMeasurement = "°C", DeviceSourceId = "box",
        });

        registry.AddOrUpdate(new HaComponentConfig
        {
            ComponentType = "switch", ObjectId = "relay", StateTopic = "box/relay", CommandTopic = "box/relay/set",
            DeviceSourceId = "box",
        });

        registry.ConfigsParsed.Should().Be(2);
        registry.TryGetStateEntries("box/temperature", out _).Should().BeTrue();
    }

    [Fact]
    public void A_device_takes_no_more_than_its_component_limit()
    {
        var registry = new HaDeviceRegistry();
        for (var i = 0; i < HaDeviceRegistry.MaxComponentsPerDevice; i++)
        {
            registry.AddOrUpdate(new HaComponentConfig
            {
                ComponentType = "binary_sensor", ObjectId = $"b{i}", UniqueId = $"b{i}", StateTopic = $"box/b{i}", DeviceSourceId = "box",
            }).Should().NotBeNull();
        }

        registry.AddOrUpdate(new HaComponentConfig
        {
            ComponentType = "binary_sensor", ObjectId = "one_more", UniqueId = "one_more", StateTopic = "box/one_more", DeviceSourceId = "box",
        }).Should().BeNull();
        registry.AddOrUpdate(new HaComponentConfig
        {
            ComponentType = "binary_sensor", ObjectId = "b0", UniqueId = "b0", StateTopic = "box/b0_renamed", DeviceSourceId = "box",
        }).Should().NotBeNull("an update of a component the device already has is not a new component");
        registry.ConfigsParsed.Should().Be(HaDeviceRegistry.MaxComponentsPerDevice);
    }

    [Fact]
    public void A_removed_device_frees_its_share_of_the_instance_limit()
    {
        var registry = new HaDeviceRegistry();
        registry.AddOrUpdate(new HaComponentConfig { ComponentType = "binary_sensor", ObjectId = "a", StateTopic = "x/a", DeviceSourceId = "x" });
        registry.AddOrUpdate(new HaComponentConfig { ComponentType = "binary_sensor", ObjectId = "b", StateTopic = "x/b", DeviceSourceId = "x" });

        registry.RemoveComponent("binary_sensor", "", "a");
        registry.RemoveComponent("binary_sensor", "", "b");

        registry.ConfigsParsed.Should().Be(0);
    }

    [Fact]
    public void A_template_past_the_length_limit_is_refused_quickly()
    {
        var template = "{{ value | a" + new string(' ', HaValueTemplate.MaxTemplateLength) + "!";
        var stopwatch = Stopwatch.StartNew();

        HaValueTemplate.TryParse(template, out _).Should().BeFalse();
        HaCommandTemplate.TryParse(new string('{', HaValueTemplate.MaxTemplateLength + 1), out _).Should().BeFalse();

        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void A_long_run_of_spaces_after_a_filter_does_not_backtrack_quadratically()
    {
        var template = "{{ value | a" + new string(' ', HaValueTemplate.MaxTemplateLength - 20) + "!";
        var stopwatch = Stopwatch.StartNew();

        HaValueTemplate.TryParse(template, out _).Should().BeFalse();

        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void Filters_with_spaces_before_their_argument_still_parse() =>
        HaValueTemplate.TryParse("{{ value_json.t | round (1) }}", out _).Should().BeTrue();

    [Fact]
    public async Task A_device_reports_no_more_than_the_state_key_limit()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config",
            """{"name":"Lamp","schema":"json","stat_t":"lamp/state","cmd_t":"lamp/set","uniq_id":"lamp","dev":{"ids":"lamp","name":"Lamp"}}""",
            retained: false, default);

        var keys = string.Join(",", Enumerable.Range(0, HaStateIngest.MaxStateKeys * 2).Select(i => $"\"k{i}\":{i}"));
        await harness.Plugin.ProcessMessageAsync("lamp/state", "{\"state\":\"ON\"," + keys + "}", retained: false, default);

        harness.LatestState("lamp").Should().BeOfType<LightDevice>().Which.IsOn.Should().BeTrue();
    }

    [Theory]
    [InlineData("a\u2028b")]
    [InlineData("a\u2029b")]
    [InlineData("a\u202Eb")]
    [InlineData("a\u0085b")]
    public void Unicode_line_separators_and_bidirectional_overrides_are_replaced_in_log_text(string value) =>
        HaLogText.Safe(value).Should().Be("a?b");

    [Fact]
    public void A_format_character_outside_the_basic_plane_is_replaced_whole_and_other_pairs_are_kept()
    {
        HaLogText.Safe("a\U000E0041b").Should().Be("a??b");
        HaLogText.Safe("a\U0001F600b").Should().Be("a\U0001F600b");
    }

    [Fact]
    public void A_lone_surrogate_is_replaced_in_log_text() =>
        HaLogText.Safe("a" + (char)0xDC00 + "b").Should().Be("a?b");

    [Fact]
    public void A_surrogate_pair_cut_by_the_length_limit_leaves_no_lone_surrogate() =>
        HaLogText.Safe("ab\U0001F600", 3).Should().Be("ab?…");

    [Fact]
    public void Log_text_from_a_device_loses_line_breaks_and_is_cut_short()
    {
        var safe = HaLogText.Safe("evil\r\nINFO forged line" + new string('x', 500));

        safe.Should().NotContain("\r").And.NotContain("\n");
        safe.Length.Should().Be(HaLogText.DefaultMaxLength + 1);
    }
}
