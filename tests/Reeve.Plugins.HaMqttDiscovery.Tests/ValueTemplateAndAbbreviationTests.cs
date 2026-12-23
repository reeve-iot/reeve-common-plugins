using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HaMqttDiscovery;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class ValueTemplateAndAbbreviationTests
{
    [Theory]
    [InlineData("{{ value_json.temperature }}", """{"temperature":21.5}""", "21.5")]
    [InlineData("{{value_json.ENERGY.Power}}", """{"ENERGY":{"Power":42}}""", "42")]
    [InlineData("{{ value_json['DS18B20'].Temperature }}", """{"DS18B20":{"Temperature":19.9}}""", "19.9")]
    [InlineData("{{ value_json[\"state\"] }}", """{"state":"ON"}""", "\"ON\"")]
    [InlineData("{{ value_json.values[1] }}", """{"values":[1,2,3]}""", "2")]
    [InlineData("{{ value_json.tempc | is_defined }}", """{"tempc":23.1}""", "23.1")]
    [InlineData("{{ value_json.occupancy }}", """{"occupancy":true}""", "true")]
    [InlineData("{{ value_json.reading | float | round(1) }}", """{"reading":"21.46"}""", "21.5")]
    [InlineData("{{ value | int }}", "17.9", "17")]
    [InlineData("{{ value }}", "ON", "\"ON\"")]
    public void Supported_templates_render_the_selected_value(string template, string payload, string expected)
    {
        HaValueTemplate.TryParse(template, out var parsed).Should().BeTrue();

        parsed!.TryRender(payload, out var value).Should().BeTrue();

        value.Should().Be(expected);
    }

    [Theory]
    [InlineData("{{ value_json.temperature }}", """{"humidity":40}""")]
    [InlineData("{{ value_json.temperature }}", "not json")]
    [InlineData("{{ value_json.temperature }}", """{"temperature":null}""")]
    public void A_template_whose_value_is_absent_renders_nothing(string template, string payload)
    {
        HaValueTemplate.TryParse(template, out var parsed).Should().BeTrue();

        parsed!.TryRender(payload, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("{{ value_json.temperature * 10 }}")]
    [InlineData("{% if value_json.on %}ON{% else %}OFF{% endif %}")]
    [InlineData("{{ value_json.state | lower }}")]
    [InlineData("{{ 'ON' if value_json.state else 'OFF' }}")]
    [InlineData("{{ value_json.a }}{{ value_json.b }}")]
    [InlineData("{{ value_json.temperature | round(16) }}")]
    [InlineData("{{ value_json.temperature | round(-1) }}")]
    [InlineData("{{ value_json.temperature | round(1.5) }}")]
    public void Templates_beyond_value_selection_are_refused(string template)
    {
        HaValueTemplate.TryParse(template, out _).Should().BeFalse();
    }

    [Fact]
    public void Topic_base_is_substituted_at_either_end_and_in_availability_entries()
    {
        var config = HaComponentConfig.Parse("switch", "", "relay", """
            {"~":"tasmota/relay1","stat_t":"~/stat/POWER","cmd_t":"cmnd/~","avty":[{"t":"~/LWT","pl_avail":"Online"}],
             "uniq_id":"relay1","dev":{"ids":["relay1-device"],"mf":"Tasmota","mdl":"Sonoff Basic"}}
            """);

        config.Should().NotBeNull();
        config!.StateTopic.Should().Be("tasmota/relay1/stat/POWER");
        config.CommandTopic.Should().Be("cmnd/tasmota/relay1");
        config.Availability[0].Topic.Should().Be("tasmota/relay1/LWT");
        config.UniqueId.Should().Be("relay1");
        config.DeviceSourceId.Should().Be("relay1-device");
        config.DeviceManufacturer.Should().Be("Tasmota");
        config.DeviceModel.Should().Be("Sonoff Basic");
    }

    [Fact]
    public void Templates_of_a_default_schema_light_on_one_shared_topic_each_feed_their_own_value()
    {
        var config = HaComponentConfig.Parse("light", "", "dimmer", """
            {"name":"Dimmer","uniq_id":"dimmer_1","stat_t":"stat/dimmer/RESULT","stat_val_tpl":"{{ value_json.POWER }}",
             "cmd_t":"cmnd/dimmer/POWER","bri_stat_t":"stat/dimmer/RESULT","bri_val_tpl":"{{ value_json.Dimmer }}",
             "bri_cmd_t":"cmnd/dimmer/Dimmer","bri_scl":100,"pl_on":"ON","pl_off":"OFF"}
            """)!;
        var registry = new HaDeviceRegistry();
        registry.AddOrUpdate(config);
        registry.TryGetStateEntries("stat/dimmer/RESULT", out var entries).Should().BeTrue();
        var state = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
            HaStateIngest.Apply(entry, """{"POWER":"ON","Dimmer":40}""", state, null);

        registry.TryGetDiscoveredDevice("dimmer_1", out var discovered).Should().BeTrue();
        var light = HaMqttStateParser.Parse(discovered!, Guid.Empty, "dimmer_1", "Dimmer",
            "{" + string.Join(",", state.Select(kv => $"\"{kv.Key}\":{kv.Value}")) + "}", true, null)
            .Should().BeOfType<LightDevice>().Subject;
        light.IsOn.Should().BeTrue();
        light.Brightness.Should().Be(40);
    }

    [Theory]
    [InlineData("rgb", "255,0,0", 255, 0, 0)]
    [InlineData("hs", "120,100", 0, 255, 0)]
    [InlineData("xy", "0.15,0.06", 0, 0, 255)]
    public void A_default_schema_colour_topic_is_read_in_its_own_format(string format, string payload, int red, int green, int blue)
    {
        var config = HaComponentConfig.Parse("light", "", "bulb", $$"""
            {"uniq_id":"bulb_1","cmd_t":"bulb/set","{{format}}_stat_t":"bulb/color","{{format}}_cmd_t":"bulb/color/set"}
            """)!;
        var registry = new HaDeviceRegistry();
        registry.AddOrUpdate(config);
        registry.TryGetStateEntries("bulb/color", out var entries).Should().BeTrue();
        var state = new Dictionary<string, string>();

        HaStateIngest.Apply(entries.Single(), payload, state, null).Should().BeTrue();

        (int.Parse(state["color_r"]), int.Parse(state["color_g"]), int.Parse(state["color_b"]))
            .Should().Be((red, green, blue));
    }

    [Theory]
    [InlineData("rgb", "0,0,255")]
    [InlineData("hs", "240,100")]
    public void A_default_schema_colour_command_is_sent_in_the_topic_format(string format, string expected)
    {
        var config = HaComponentConfig.Parse("light", "", "bulb", $$"""
            {"uniq_id":"bulb_1","cmd_t":"bulb/set","{{format}}_stat_t":"bulb/color","{{format}}_cmd_t":"bulb/color/set"}
            """)!;
        var registry = new HaDeviceRegistry();
        var result = registry.AddOrUpdate(config)!;
        registry.TryGetCommandRoutes(result.DeviceSourceId, out var routes).Should().BeTrue();

        var commands = HaMqttCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Color("light.color", new ColorValue(0, 0, 255))),
            result.DiscoveredDevice, routes!);

        commands.Should().ContainSingle().Which.Should().Be(new HaMqttCommand("bulb/color/set", expected));
    }

    [Fact]
    public void A_json_schema_light_in_kelvin_reports_and_takes_colour_temperature_in_kelvin()
    {
        var config = HaComponentConfig.Parse("light", "", "ct", """
            {"uniq_id":"ct_1","schema":"json","cmd_t":"ct/set","stat_t":"ct/state","sup_clrm":["color_temp"],
             "color_temp_kelvin":true,"min_kelvin":2700,"max_kelvin":6500}
            """)!;
        var registry = new HaDeviceRegistry();
        var result = registry.AddOrUpdate(config)!;
        registry.TryGetStateEntries("ct/state", out var entries).Should().BeTrue();
        var state = new Dictionary<string, string>();
        HaStateIngest.Apply(entries.Single(), """{"state":"ON","color_mode":"color_temp","color_temp":4000,"brightness":255}""", state, null);
        registry.TryGetCommandRoutes(result.DeviceSourceId, out var routes).Should().BeTrue();

        var light = HaMqttStateParser.Parse(result.DiscoveredDevice, Guid.Empty, "ct_1", "CT",
            "{" + string.Join(",", state.Select(kv => $"\"{kv.Key}\":{kv.Value}")) + "}", true, null)
            .Should().BeOfType<LightDevice>().Subject;
        var commands = HaMqttCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Number("light.colorTemperature", 3000)),
            result.DiscoveredDevice, routes!);

        light.ColorTemperature.Should().Be(4000);
        commands.Should().ContainSingle().Which.Should().Be(new HaMqttCommand("ct/set", """{"color_temp":3000,"state":"ON"}"""));
    }
}
