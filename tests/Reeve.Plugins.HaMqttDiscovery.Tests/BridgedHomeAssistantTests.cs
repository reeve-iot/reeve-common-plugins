using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class BridgedHomeAssistantTests
{
    private const string BedLight = """
        {"~":"hass/light/bed_light","uniq_id":"bed_light","stat_t":"~/state","schema":"JSON","cmd_t":"hass/light/bed_light/set_light",
         "brightness":true,"clr_temp_k":true,"min_k":2000,"max_k":6535,"sup_clrm":["color_temp","hs"],"effect":true,"fx_list":["rainbow","off"]}
        """;

    private const string LivingRoomFan = """
        {"~":"hass/fan/living","uniq_id":"living_fan","stat_t":"~/state","cmd_t":"hass/fan/living/set","pl_off":"off","pl_on":"on",
         "pr_modes":["auto","smart","sleep","on"],"pr_mode_cmd_t":"hass/fan/living/command_preset","pr_mode_stat_t":"~/attributes",
         "pr_mode_val_tpl":"{{ value_json['preset_mode'] }}","pct_stat_t":"~/percentage","pct_cmd_t":"hass/fan/living/command_percentage",
         "spd_rng_min":1,"spd_rng_max":3.0}
        """;

    private const string FrontDoor = """
        {"~":"hass/lock/front_door","uniq_id":"front_door","stat_t":"~/state","cmd_t":"hass/lock/front_door/set",
         "stat_locked":"locked","stat_unlocked":"unlocked","cmd_tpl":"{ \"action\": \"{{ value }}\", \"code\":\"{{ code }}\" }"}
        """;

    public static TheoryData<DeviceCommandValue, string> LightCommands() => new()
    {
        { DeviceCommandValue.Number("light.brightness", 20), """{"brightness":51,"state":"ON"}""" },
        { DeviceCommandValue.Number("light.colorTemperature", 3000), """{"color_temp":3000,"state":"ON"}""" },
        { DeviceCommandValue.Color("light.color", new ColorValue(255, 0, 0)), """{"color":{"h":0,"s":100},"state":"ON"}""" },
        { DeviceCommandValue.OpenEnum("light.effect", "rainbow"), """{"effect":"rainbow","state":"ON"}""" },
        { DeviceCommandValue.Toggle("light.isOn", false), """{"state":"OFF"}""" },
    };

    [Theory]
    [MemberData(nameof(LightCommands))]
    public async Task A_json_light_command_always_names_the_state(DeviceCommandValue value, string expected)
    {
        var harness = await StartWithAsync("light", "bed_light", BedLight);

        await SendAsync(harness, "bed_light", DeviceType.Light, value);

        harness.Published.Should().ContainSingle().Which.Payload.Should().Be(expected);
    }

    [Fact]
    public async Task An_effect_of_a_light_with_topics_is_published_to_its_effect_topic()
    {
        var harness = await StartWithAsync("light", "strip", """
            {"uniq_id":"strip","stat_t":"strip","cmd_t":"strip/set","fx_stat_t":"strip/fx","fx_cmd_t":"strip/fx/set","fx_list":["rainbow"]}
            """);

        await SendAsync(harness, "strip", DeviceType.Light, DeviceCommandValue.OpenEnum("light.effect", "rainbow"));

        PublishedPairs(harness).Should().Equal(("strip/fx/set", "rainbow"));
    }

    [Fact]
    public async Task A_fan_preset_mode_is_published_to_its_preset_topic()
    {
        var harness = await StartWithAsync("fan", "living", LivingRoomFan);

        await SendAsync(harness, "living_fan", DeviceType.Fan, DeviceCommandValue.OpenEnum("fan.presetMode", "smart"));

        PublishedPairs(harness).Should().Equal(("hass/fan/living/command_preset", "smart"));
    }

    [Fact]
    public async Task A_fan_offers_its_speed_as_a_percentage_whatever_its_speed_range()
    {
        var harness = await StartWithAsync("fan", "living", LivingRoomFan);

        var speed = harness.Discovered[^1].Should().BeOfType<DiscoveredFanDevice>().Which.SpeedPercent!;

        (speed.MinValue, speed.MaxValue, speed.Unit).Should().Be((0, 100, "%"));
    }

    [Theory]
    [InlineData(0, "0")]
    [InlineData(1, "1")]
    [InlineData(33, "1")]
    [InlineData(50, "2")]
    [InlineData(67, "2")]
    [InlineData(100, "3")]
    public async Task A_fan_percentage_is_sent_as_the_matching_step_of_its_speed_range(double percent, string expected)
    {
        var harness = await StartWithAsync("fan", "living", LivingRoomFan);

        await SendAsync(harness, "living_fan", DeviceType.Fan, DeviceCommandValue.Number("fan.percent", percent));

        PublishedPairs(harness).Should().Equal(("hass/fan/living/command_percentage", expected));
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("1", 33)]
    [InlineData("2", 67)]
    [InlineData("3", 100)]
    public async Task A_fan_reports_the_step_of_its_speed_range_as_a_percentage(string payload, int expected)
    {
        var harness = await StartWithAsync("fan", "living", LivingRoomFan);

        await ReceiveAsync(harness, "hass/fan/living/percentage", payload);

        var fan = harness.LatestState("living_fan").Should().BeOfType<FanDevice>().Subject;
        fan.Percent.Should().Be(expected);
        fan.ReportedKeys.Should().BeEquivalentTo(["fan.percent"]);
    }

    [Theory]
    [InlineData("66", 66)]
    [InlineData("100", 100)]
    [InlineData("250", 100)]
    public async Task A_fan_speed_above_its_speed_range_is_read_as_a_percentage(string payload, int expected)
    {
        var harness = await StartWithAsync("fan", "living", LivingRoomFan);

        await ReceiveAsync(harness, "hass/fan/living/percentage", payload);

        harness.LatestState("living_fan").Should().BeOfType<FanDevice>().Which.Percent.Should().Be(expected);
    }

    [Fact]
    public async Task A_fan_speed_that_is_not_a_number_keeps_the_last_percentage()
    {
        var harness = await StartWithAsync("fan", "living", LivingRoomFan);
        await ReceiveAsync(harness, "hass/fan/living/percentage", "3");

        await ReceiveAsync(harness, "hass/fan/living/percentage", "None");
        await ReceiveAsync(harness, "hass/fan/living/state", "on");

        harness.LatestState("living_fan").Should().BeOfType<FanDevice>().Which.Percent.Should().Be(100);
    }

    [Theory]
    [InlineData(LockStateTokens.Locked, """{ "action": "LOCK", "code":"" }""")]
    [InlineData(LockStateTokens.Unlocked, """{ "action": "UNLOCK", "code":"" }""")]
    public async Task A_lock_whose_template_takes_a_code_is_operated_without_one(string token, string expected)
    {
        var harness = await StartWithAsync("lock", "front_door", FrontDoor);

        await SendAsync(harness, "front_door", DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", token));

        PublishedPairs(harness).Should().Equal(("hass/lock/front_door/set", expected));
    }

    [Fact]
    public void A_code_is_a_template_variable_of_a_lock_only() =>
        HaComponentConfig.Parse("switch", "", "s", """{"cmd_t":"s/set","cmd_tpl":"{{ value }}{{ code }}"}""")!
            .RefusedCommandTemplates.Should().ContainSingle();

    [Fact]
    public async Task A_thermostat_reports_its_heating_and_cooling_setpoints()
    {
        var harness = await StartWithAsync("climate", "ecobee", Thermostat("off", "cool", "heat_cool"));

        await ReceiveAsync(harness, "hass/climate/ecobee/target_temp_low", "21");
        await ReceiveAsync(harness, "hass/climate/ecobee/target_temp_high", "24.5");

        var climate = harness.LatestState("ecobee").Should().BeOfType<ClimateDevice>().Subject;
        (climate.HeatingSetpoint, climate.CoolingSetpoint).Should().Be((21, 24.5));
        climate.ReportedKeys.Should().BeEquivalentTo(["climate.coolingSetpoint"]);
    }

    [Theory]
    [InlineData("heat_cool", "heat_cool")]
    [InlineData("auto", "auto")]
    [InlineData("heat_cool,auto", "auto")]
    public async Task Auto_mode_is_sent_as_the_mode_the_thermostat_has_for_it(string modes, string expected)
    {
        var harness = await StartWithAsync("climate", "ecobee", Thermostat(["off", .. modes.Split(',')]));

        await SendAsync(harness, "ecobee", DeviceType.Climate, DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.Auto));

        PublishedPairs(harness).Should().Equal(("hass/climate/ecobee/command_mode", expected));
    }

    [Fact]
    public async Task A_thermostat_in_heat_cool_mode_reports_auto()
    {
        var harness = await StartWithAsync("climate", "ecobee", Thermostat("off", "heat_cool", "auto"));

        await ReceiveAsync(harness, "hass/climate/ecobee/hvac_mode", "heat_cool");

        harness.LatestState("ecobee").Should().BeOfType<ClimateDevice>().Which.Mode.Should().Be(ClimateModeTokens.Auto);
    }

    [Fact]
    public async Task A_cover_without_a_position_reports_none()
    {
        var harness = await StartWithAsync("cover", "roof", """{"uniq_id":"roof","stat_t":"roof","cmd_t":"roof/set"}""");

        await ReceiveAsync(harness, "roof", "open");

        harness.LatestState("roof").Should().BeOfType<CoverDevice>().Which.Position.Should().BeNull();
    }

    [Theory]
    [InlineData("carbon_monoxide", "ppm", "54")]
    [InlineData("gas", "m³", "12.5")]
    public async Task A_reading_without_a_capability_is_shown_as_a_property(string deviceClass, string unit, string payload)
    {
        var harness = await StartWithAsync("sensor", "s", $$"""
            {"uniq_id":"s","name":"Reading","stat_t":"s/state","dev_cla":"{{deviceClass}}","unit_of_meas":"{{unit}}"}
            """);

        await ReceiveAsync(harness, "s/state", payload);

        var property = harness.LatestState("s").Should().BeOfType<SensorDevice>().Which.UnmappedProperties.Should().ContainSingle().Subject;
        (property.Key, property.DisplayName, property.Unit, property.CurrentValue, property.ValueType, property.Writable)
            .Should().Be((deviceClass, "Reading", unit, payload, UnmappedPropertyValueType.Number, false));
    }

    [Fact]
    public async Task A_reading_with_a_capability_is_not_repeated_as_a_property()
    {
        var harness = await StartWithAsync("sensor", "t", """{"uniq_id":"t","stat_t":"t/state","dev_cla":"temperature","unit_of_meas":"°C"}""");

        harness.Discovered[^1].UnmappedProperties.Should().BeNull();
    }

    [Fact]
    public async Task A_number_shows_its_value_and_takes_a_new_one()
    {
        var harness = await StartWithAsync("number", "volume", """
            {"uniq_id":"volume","name":"Volume","stat_t":"n/state","cmd_t":"n/set","min":0,"max":100,"step":1}
            """);

        await ReceiveAsync(harness, "n/state", "42.0");
        await harness.Plugin.SendDeviceCommandAsync("volume", "set", """{"volume":50}""", default);

        var property = harness.LatestState("volume").Should().BeOfType<SensorDevice>().Which.UnmappedProperties.Should().ContainSingle().Subject;
        (property.Key, property.CurrentValue, property.ValueType, property.Writable)
            .Should().Be(("volume", "42.0", UnmappedPropertyValueType.Number, true));
        PublishedPairs(harness).Should().Equal(("n/set", "50"));
    }

    [Fact]
    public async Task A_select_shows_its_value_and_its_options()
    {
        var harness = await StartWithAsync("select", "speed", """
            {"uniq_id":"speed","stat_t":"sel/state","cmd_t":"sel/set","options":["light_speed","ludicrous_speed"]}
            """);

        await ReceiveAsync(harness, "sel/state", "ludicrous_speed");

        var property = harness.LatestState("speed").Should().BeOfType<SensorDevice>().Which.UnmappedProperties.Should().ContainSingle().Subject;
        (property.CurrentValue, property.ValueType, property.Writable).Should().Be(("ludicrous_speed", UnmappedPropertyValueType.Enum, true));
        property.AllowedValues.Should().Equal("light_speed", "ludicrous_speed");
    }

    [Theory]
    [InlineData("on")]
    [InlineData("1")]
    public async Task An_option_that_looks_like_a_switch_state_is_sent_as_it_is(string option)
    {
        var harness = await StartWithAsync("select", "mode", """{"uniq_id":"mode","stat_t":"m","cmd_t":"m/set","options":["on","1"]}""");

        await harness.Plugin.SendDeviceCommandAsync("mode", "set", $$"""{"mode":"{{option}}"}""", default);

        PublishedPairs(harness).Should().Equal(("m/set", option));
    }

    [Fact]
    public async Task A_siren_is_switched_with_its_own_payloads()
    {
        var harness = await StartWithAsync("siren", "alarm", """{"uniq_id":"alarm","stat_t":"s","cmd_t":"s/set","pl_on":"WAIL"}""");

        await harness.Plugin.SendDeviceCommandAsync("alarm", "set", """{"alarm":"on"}""", default);
        await harness.Plugin.SendDeviceCommandAsync("alarm", "set", """{"alarm":false}""", default);

        PublishedPairs(harness).Should().Equal(("s/set", "WAIL"), ("s/set", "OFF"));
    }

    [Fact]
    public async Task A_reading_beside_a_thermostat_is_shown_as_a_property_of_it()
    {
        var harness = await StartWithAsync("climate", "ecobee", """{"mode_cmd_t":"c/mode/set","mode_stat_t":"c/mode","dev":{"ids":["ecobee"]}}""");
        await ReceiveAsync(harness, "homeassistant/sensor/h/config",
            """{"name":"Humidity","stat_t":"c/h","dev_cla":"humidity","unit_of_meas":"%","dev":{"ids":["ecobee"]}}""");

        await ReceiveAsync(harness, "c/h", "48");

        harness.LatestState("ecobee").Should().BeOfType<ClimateDevice>().Which.UnmappedProperties.Should().ContainSingle()
            .Which.CurrentValue.Should().Be("48");
    }

    private static string Thermostat(params string[] modes) => $$"""
        {"~":"hass/climate/ecobee","uniq_id":"ecobee","mode_cmd_t":"hass/climate/ecobee/command_mode","mode_stat_t":"~/hvac_mode",
         "modes":[{{string.Join(',', modes.Select(mode => $"\"{mode}\""))}}],"temp_stat_t":"~/temperature","temp_cmd_t":"hass/climate/ecobee/command_temperature",
         "temp_lo_stat_t":"~/target_temp_low","temp_hi_stat_t":"~/target_temp_high","temp_unit":"C","min_temp":7,"max_temp":35}
        """;

    private static async Task<PluginHarness> StartWithAsync(string component, string objectId, string config)
    {
        var harness = await PluginHarness.StartAsync();
        await ReceiveAsync(harness, $"homeassistant/{component}/{objectId}/config", config);
        return harness;
    }

    private static Task ReceiveAsync(PluginHarness harness, string topic, string payload) =>
        harness.Plugin.ProcessMessageAsync(topic, payload, retained: false, default);

    private static Task SendAsync(PluginHarness harness, string sourceId, DeviceType type, DeviceCommandValue value) =>
        harness.Plugin.SendDeviceCommandAsync(sourceId, DeviceCommand.Single(type, value), default);

    private static IEnumerable<(string Topic, string Payload)> PublishedPairs(PluginHarness harness) =>
        harness.Published.Select(message => (message.Topic, message.Payload));
}
