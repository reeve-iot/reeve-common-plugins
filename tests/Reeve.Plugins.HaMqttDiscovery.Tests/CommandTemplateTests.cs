using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class CommandTemplateTests
{
    [Theory]
    [InlineData("""{"state": "{{ value }}"}""", "ON", """{"state": "ON"}""")]
    [InlineData("""{"brightness": {{value}}}""", "128", """{"brightness": 128}""")]
    [InlineData("{{ value | int }}", "21.7", "21")]
    [InlineData("{{ value | round(1) }}", "21.66", "21.7")]
    [InlineData("set", "ON", "set")]
    [InlineData("  {{ value }}\n", "ON", "ON")]
    [InlineData("{{ value | default('') }}", "3", "3")]
    [InlineData("{{ value | default(0) | int }}", "3.6", "3")]
    public void A_template_of_value_placeholders_renders_the_payload_into_it(string template, string value, string expected)
    {
        HaCommandTemplate.TryParse(template, out var parsed).Should().BeTrue();

        parsed!.TryRender(value, out var rendered).Should().BeTrue();
        rendered.Should().Be(expected);
    }

    [Theory]
    [InlineData("{% if value == 'ON' %}1{% else %}0{% endif %}")]
    [InlineData("{{ value_json.state }}")]
    [InlineData("{{ states('sensor.x') }}")]
    [InlineData("{{ value | upper }}")]
    [InlineData("{{ {0:'off', 1:'low'}[value] | default('') }}")]
    [InlineData("{{ value }} }}")]
    [InlineData("{{ value")]
    public void A_template_beyond_value_placeholders_is_refused(string template) =>
        HaCommandTemplate.TryParse(template, out _).Should().BeFalse();

    private static string Thermostat(string commandTemplate) => $$$"""
        {"name":"Hall","uniq_id":"hall_tstat","temperature_state_topic":"hall/target",
         "temperature_command_topic":"hall/target/set","temperature_command_template":"{{{commandTemplate}}}",
         "mode_command_topic":"hall/mode/set","modes":["off","heat"],
         "dev":{"ids":"hall_tstat"}}
        """;

    [Fact]
    public async Task A_setpoint_is_sent_through_the_command_template()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/climate/hall/config",
            Thermostat("""{\"setpoint\": {{ value }}}"""), retained: false, default);

        await harness.Plugin.SendDeviceCommandAsync(
            "hall_tstat", DeviceCommand.Single(DeviceType.Climate, DeviceCommandValue.Number("climate.targetTemperature", 21.5)), default);

        harness.Published.Should().ContainSingle().Which.Payload.Should().Be("""{"setpoint": 21.5}""");
    }

    [Fact]
    public async Task A_command_with_an_unsupported_template_is_refused_and_not_sent_raw()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/climate/hall/config",
            Thermostat("{% if value > 20 %}hot{% endif %}"), retained: false, default);

        var send = () => harness.Plugin.SendDeviceCommandAsync(
            "hall_tstat", DeviceCommand.Single(DeviceType.Climate, DeviceCommandValue.Number("climate.targetTemperature", 21.5)), default);

        await send.Should().ThrowAsync<NotSupportedException>();
        harness.Published.Should().BeEmpty();
        harness.Warnings.Should().Contain(w => w.Contains("temperature_command_template", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_light_whose_brightness_template_is_refused_does_not_offer_brightness_control()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config", """
            {"name":"Lamp","uniq_id":"lamp_1","cmd_t":"lamp/set","stat_t":"lamp/state","bri_cmd_t":"lamp/bri/set",
             "bri_stat_t":"lamp/bri","bri_cmd_tpl":"{% if value > 0 %}{{ value }}{% endif %}","dev":{"ids":"lamp"}}
            """, retained: false, default);

        harness.Discovered.Last().Should().BeOfType<DiscoveredLightDevice>().Which.Brightness!.IsControllable.Should().BeFalse();
        var send = () => harness.Plugin.SendDeviceCommandAsync("lamp", new DeviceCommand(DeviceType.Light,
            [DeviceCommandValue.Toggle("light.isOn", true), DeviceCommandValue.Number("light.brightness", 50)]), default);
        await send.Should().ThrowAsync<NotSupportedException>();
        harness.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task A_cover_position_goes_through_the_zigbee2mqtt_position_template()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/cover/blind/config", """
            {"name":"Blind","uniq_id":"blind_1","cmd_t":"z2m/blind/set","stat_t":"z2m/blind","set_pos_t":"z2m/blind/set",
             "pos_t":"z2m/blind","set_pos_tpl":"{ \"position\": {{ position }} }","pos_tpl":"{{ value_json.position }}",
             "dev":{"ids":"blind"}}
            """, retained: false, default);

        await harness.Plugin.SendDeviceCommandAsync(
            "blind", DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Number("cover.position", 40)), default);

        harness.Published.Should().ContainSingle().Which.Payload.Should().Be("""{ "position": 40 }""");
    }

    [Fact]
    public void Position_is_a_template_variable_of_the_position_template_only() =>
        HaCommandTemplate.TryParse("{{ position }}", out _).Should().BeFalse();

    [Fact]
    public async Task A_zigbee2mqtt_native_speed_fan_sends_its_speed_raw()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/fan/0x00158d0001/fan/config", """
            {"name":null,"uniq_id":"0x00158d0001_fan_zigbee2mqtt","cmd_t":"zigbee2mqtt/Fan/set/state","stat_t":"zigbee2mqtt/Fan",
             "state_value_template":"{{ value_json.state }}","pct_stat_t":"zigbee2mqtt/Fan","pct_val_tpl":"{{ value_json.speed }}",
             "pct_cmd_t":"zigbee2mqtt/Fan/set/speed","pct_cmd_tpl":"{{ value | default('') }}","spd_rng_min":1,"spd_rng_max":254,
             "dev":{"ids":["zigbee2mqtt_0x00158d0001"],"name":"Fan"}}
            """, retained: false, default);

        await harness.Plugin.SendDeviceCommandAsync(
            "zigbee2mqtt_0x00158d0001", DeviceCommand.Single(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 100)), default);

        var published = harness.Published.Should().ContainSingle().Subject;
        published.Topic.Should().Be("zigbee2mqtt/Fan/set/speed");
        published.Payload.Should().Be("254");
    }
}
