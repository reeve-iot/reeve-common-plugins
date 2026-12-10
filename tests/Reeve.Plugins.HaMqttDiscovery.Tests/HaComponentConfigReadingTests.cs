namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class HaComponentConfigReadingTests
{
    private static HaComponentConfig Parse(string json, string componentType = "light", string nodeId = "", HaCommandTopicPolicy? policy = null) =>
        HaComponentConfig.Parse(componentType, nodeId, "obj", json, policy)!;

    private static HaCommandTopicPolicy Allow(string patterns) => HaCommandTopicPolicy.Create(patterns, "homeassistant", out _)!;

    [Theory]
    [InlineData("""{"device":{"identifiers":"plain","connections":[["mac","aa"]]},"unique_id":"u"}""", "plain")]
    [InlineData("""{"device":{"identifiers":[["vendor","node","extra"],"later"]},"unique_id":"u"}""", "vendor_node")]
    [InlineData("""{"device":{"identifiers":[["only"]]},"unique_id":"u"}""", "only")]
    [InlineData("""{"device":{"identifiers":[["", "  "], "later"]},"unique_id":"u"}""", null)]
    [InlineData("""{"device":{"identifiers":[7, "second"]},"unique_id":"u"}""", "second")]
    [InlineData("""{"device":{"identifiers":[[7, 8]]},"unique_id":"u"}""", "7_8")]
    [InlineData("""{"device":{"identifiers":[7],"connections":[["mac"],["mac","aa"],["zigbee","bb"]]},"unique_id":"u"}""", "mac_aa")]
    [InlineData("""{"device":{"connections":[["mac"]]},"unique_id":"u"}""", "u")]
    [InlineData("""{"device":"not-an-object","unique_id":"u"}""", "u")]
    [InlineData("""{"device":{"identifiers":{"a":1}},"unique_id":"u"}""", "u")]
    public void The_device_is_identified_by_its_identifiers_then_its_connections_then_the_unique_id(string json, string? expected)
    {
        var config = Parse(json);

        config.DeviceSourceId.Should().Be(expected ?? "u");
    }

    [Theory]
    [InlineData("", "light_obj")]
    [InlineData("node", "light_node_obj")]
    [InlineData("  ", "light_obj")]
    public void A_component_without_device_identity_or_unique_id_is_its_own_device(string nodeId, string expected) =>
        Parse("""{"name":"x"}""", nodeId: nodeId).DeviceSourceId.Should().Be(expected);

    [Fact]
    public void The_device_name_model_and_manufacturer_are_read_from_the_device_block()
    {
        var config = Parse("""{"device":{"identifiers":"d","name":"Desk","model":"M1","manufacturer":"Acme"}}""");

        config.DeviceName.Should().Be("Desk");
        config.DeviceModel.Should().Be("M1");
        config.DeviceManufacturer.Should().Be("Acme");
    }

    [Theory]
    [InlineData("[1]")]
    [InlineData("{not json")]
    [InlineData("null")]
    [InlineData(" ")]
    public void A_config_that_is_not_a_json_object_is_not_read(string json) =>
        HaComponentConfig.Parse("light", "", "obj", json).Should().BeNull();

    [Fact]
    public void Refused_command_topics_are_listed_in_a_fixed_order_with_the_colour_topics_first()
    {
        var config = Parse("""
            {"fan_mode_command_topic":"evil/1","effect_command_topic":"evil/2","percentage_command_topic":"evil/3",
             "preset_mode_command_topic":"evil/4","set_position_topic":"evil/5","mode_command_topic":"evil/6",
             "temperature_high_command_topic":"evil/7","temperature_low_command_topic":"evil/8","temperature_command_topic":"evil/9",
             "color_temp_command_topic":"evil/10","brightness_command_topic":"evil/11","command_topic":"evil/12",
             "rgb_command_topic":"evil/13","xy_command_topic":"evil/14","hs_command_topic":"evil/15"}
            """, policy: Allow("ok/#"));

        config.RefusedCommandTopics.Select(refused => refused.Key).Should().Equal(
            "hs_command_topic", "xy_command_topic", "rgb_command_topic", "command_topic", "brightness_command_topic",
            "color_temp_command_topic", "temperature_command_topic", "temperature_low_command_topic",
            "temperature_high_command_topic", "mode_command_topic", "set_position_topic", "preset_mode_command_topic",
            "percentage_command_topic", "effect_command_topic", "fan_mode_command_topic");
        config.RefusedCommandTopics.Should().OnlyContain(refused => refused.Topic.StartsWith("evil/") && refused.Reason.Length > 0);
        config.CommandTopic.Should().BeNull();
        config.ColorCommandTopic.Should().BeNull();
        config.ColorCommandFormat.Should().Be(HaColorFormat.HueSaturation);
    }

    [Theory]
    [InlineData("""{"hs_command_topic":"ok/hs","xy_command_topic":"ok/xy"}""", "ok/hs", HaColorFormat.HueSaturation)]
    [InlineData("""{"hs_command_topic":"evil/hs","xy_command_topic":"ok/xy","rgb_command_topic":"ok/rgb"}""", "ok/xy", HaColorFormat.Xy)]
    [InlineData("""{"hs_command_topic":"evil/hs","rgb_command_topic":"ok/rgb"}""", "ok/rgb", HaColorFormat.Rgb)]
    [InlineData("""{"rgb_command_topic":"ok/rgb","rgb_state_topic":"ok/rgb/state"}""", "ok/rgb", HaColorFormat.Rgb)]
    public void The_colour_command_topic_is_the_first_allowed_format_the_config_names(string json, string topic, HaColorFormat format)
    {
        var config = Parse(json, policy: Allow("ok/#"));

        config.ColorCommandTopic.Should().Be(topic);
        config.ColorCommandFormat.Should().Be(format);
    }

    [Fact]
    public void A_colour_command_topic_with_an_unsupported_template_stops_the_search_for_another_format()
    {
        var config = Parse("""
            {"hs_command_topic":"ok/hs","hs_command_template":"{{ value | upper }}","xy_command_topic":"ok/xy"}
            """, policy: Allow("ok/#"));

        config.ColorCommandTopic.Should().BeNull();
        config.ColorCommandFormat.Should().Be(HaColorFormat.HueSaturation);
        config.RefusedCommandTemplates.Should().Equal("hs_command_template \"{{ value | upper }}\"");
    }

    [Fact]
    public void Command_templates_are_kept_per_topic_and_unsupported_ones_drop_their_topic_in_a_fixed_order()
    {
        var config = Parse("""
            {"command_topic":"a/set","command_template":"{{ value | upper }}",
             "brightness_command_topic":"a/bri","brightness_command_template":"{\"b\": {{ value }}}",
             "set_position_topic":"a/pos","set_position_template":"{{ position }}",
             "mode_command_topic":"a/mode","mode_command_template":"{% if %}",
             "effect_command_topic":"a/fx","effect_command_template":"{{ value }}"}
            """, componentType: "climate");

        config.CommandTopic.Should().BeNull();
        config.BrightnessCommandTopic.Should().Be("a/bri");
        config.SetPositionTopic.Should().Be("a/pos");
        config.ModeCommandTopic.Should().BeNull();
        config.EffectCommandTopic.Should().Be("a/fx");
        config.CommandTemplates.Keys.Should().BeEquivalentTo("brightness_command_template", "set_position_template", "effect_command_template");
        config.RefusedCommandTemplates.Should().Equal("command_template \"{{ value | upper }}\"", "mode_command_template \"{% if %}\"");
    }

    [Fact]
    public void The_command_template_of_a_light_or_cover_command_topic_is_not_used()
    {
        foreach (var type in new[] { "light", "cover" })
        {
            var config = Parse("""{"command_topic":"a/set","command_template":"{{ value | upper }}"}""", componentType: type);

            config.CommandTopic.Should().Be("a/set");
            config.CommandTemplates.Should().BeEmpty();
            config.RefusedCommandTemplates.Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData("""{"min_mireds":100,"max_mireds":400,"max_kelvin":5000,"min_kelvin":2000}""", "light", 100.0, 400.0)]
    [InlineData("""{"max_color_temp_kelvin":5000,"max_kelvin":4000,"min_color_temp_kelvin":2500,"min_kelvin":2000}""", "light", 200.0, 400.0)]
    [InlineData("""{"max_kelvin":4000,"min_kelvin":2000}""", "light", 250.0, 500.0)]
    [InlineData("""{"schema":"JSON"}""", "light", 153.0, 500.0)]
    [InlineData("""{"schema":"json","min_mireds":200}""", "light", 200.0, 500.0)]
    [InlineData("""{"schema":"json"}""", "switch", null, null)]
    [InlineData("""{}""", "light", null, null)]
    public void The_colour_temperature_range_is_read_in_mireds_from_mireds_or_kelvin_with_json_light_defaults(
        string json, string componentType, double? minMireds, double? maxMireds)
    {
        var config = Parse(json, componentType);

        config.MinMireds.Should().Be(minMireds);
        config.MaxMireds.Should().Be(maxMireds);
    }
}
