using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class ApplianceComponentTests
{
    private const string Valve = """{"uniq_id":"v","stat_t":"v/state","cmd_t":"v/set","pos":0,"pl_open":"OPEN","pl_cls":"CLOSE"}""";

    private const string PositionValve = """{"uniq_id":"v","stat_t":"v/state","cmd_t":"v/set","pos":true}""";

    private const string Hygrostat = """
        {"~":"h","uniq_id":"h","stat_t":"~/state","cmd_t":"h/set","pl_off":"off","pl_on":"on","dev_cla":"dehumidifier","hum_cmd_t":"h/humidity/set",
         "hum_stat_t":"~/humidity","curr_hum_t":"~/current","min_hum":30,"max_hum":80,"modes":["home","eco"],"mode_stat_t":"~/mode","mode_cmd_t":"h/mode/set"}
        """;

    private const string WaterHeater = """
        {"~":"w","uniq_id":"w","curr_temp_t":"~/current","temp_stat_t":"~/temperature","temp_cmd_t":"w/temperature/set","temp_unit":"C",
         "min_temp":43.3,"max_temp":60.0,"modes":["eco","gas","off"],"mode_stat_t":"~/mode","mode_cmd_t":"w/mode/set",
         "pow_cmd_t":"w/set","pl_on":"on","pl_off":"off"}
        """;

    private const string Vacuum = """
        {"uniq_id":"r","stat_t":"r/state","cmd_t":"r/set","sup_feat":["start","pause","stop","return_home","fan_speed","battery","locate"],
         "fanspd_lst":["min","max"],"set_fan_spd_t":"r/fan/set"}
        """;

    private const string AlarmPanel = """
        {"uniq_id":"a","stat_t":"a/state","cmd_t":"a/set","cmd_tpl":"{ \"action\": \"{{ action }}\", \"code\":\"{{ code }}\" }","code":"REMOTE_CODE"}
        """;

    [Theory]
    [InlineData("open", true)]
    [InlineData("opening", true)]
    [InlineData("closing", true)]
    [InlineData("closed", false)]
    public async Task A_valve_reports_whether_it_is_open(string payload, bool expected)
    {
        var harness = await StartWithAsync("valve", "v", Valve);

        await ReceiveAsync(harness, "v/state", payload);

        var valve = harness.LatestState("v").Should().BeOfType<ValveDevice>().Subject;
        valve.IsOpen.Should().Be(expected);
        valve.Position.Should().BeNull();
    }

    [Theory]
    [InlineData(true, "OPEN")]
    [InlineData(false, "CLOSE")]
    public async Task A_valve_is_opened_and_closed_with_its_payloads(bool open, string expected)
    {
        var harness = await StartWithAsync("valve", "v", Valve);

        await SendAsync(harness, "v", DeviceType.Valve, DeviceCommandValue.Toggle("valve.isOpen", open));

        PublishedPairs(harness).Should().Equal(("v/set", expected));
    }

    [Fact]
    public async Task A_valve_whose_position_flag_is_a_number_other_than_zero_takes_a_position()
    {
        var harness = await StartWithAsync("valve", "v", """{"uniq_id":"v","stat_t":"v/state","cmd_t":"v/set","pos":4}""");

        await ReceiveAsync(harness, "v/state", "70");
        await SendAsync(harness, "v", DeviceType.Valve, DeviceCommandValue.Number("valve.position", 40));

        harness.LatestState("v").Should().BeOfType<ValveDevice>().Which.Position.Should().Be(70);
        PublishedPairs(harness).Should().Equal(("v/set", "40"));
    }

    [Theory]
    [InlineData("0", false, 0)]
    [InlineData("40", true, 40)]
    [InlineData("""{"state":"opening","position":10}""", true, 10)]
    public async Task A_valve_that_reports_its_position_is_open_above_zero(string payload, bool open, int position)
    {
        var harness = await StartWithAsync("valve", "v", PositionValve);

        await ReceiveAsync(harness, "v/state", payload);

        var valve = harness.LatestState("v").Should().BeOfType<ValveDevice>().Subject;
        (valve.IsOpen, valve.Position).Should().Be((open, position));
        valve.ReportedKeys.Should().BeEquivalentTo(["valve.position"]);
    }

    [Fact]
    public async Task A_valve_that_reports_its_position_is_at_zero_once_it_says_closed()
    {
        var harness = await StartWithAsync("valve", "v", PositionValve);

        await ReceiveAsync(harness, "v/state", "10");
        await ReceiveAsync(harness, "v/state", "closed");

        var valve = harness.LatestState("v").Should().BeOfType<ValveDevice>().Subject;
        (valve.IsOpen, valve.Position).Should().Be((false, 0));
    }

    public static TheoryData<DeviceCommandValue, string> PositionValveCommands() => new()
    {
        { DeviceCommandValue.Number("valve.position", 40), "40" },
        { DeviceCommandValue.Toggle("valve.isOpen", true), "100" },
        { DeviceCommandValue.Toggle("valve.isOpen", false), "0" },
    };

    [Theory]
    [MemberData(nameof(PositionValveCommands))]
    public async Task A_valve_that_reports_its_position_takes_a_position(DeviceCommandValue value, string expected)
    {
        var harness = await StartWithAsync("valve", "v", PositionValve);

        await SendAsync(harness, "v", DeviceType.Valve, value);

        PublishedPairs(harness).Should().Equal(("v/set", expected));
    }

    [Fact]
    public async Task A_valve_whose_position_runs_backwards_is_shown_and_set_in_percent_open()
    {
        var harness = await StartWithAsync("valve", "v", """{"uniq_id":"v","stat_t":"v/state","cmd_t":"v/set","pos":true,"pos_open":0,"pos_clsd":50}""");

        await ReceiveAsync(harness, "v/state", "40");
        await SendAsync(harness, "v", DeviceType.Valve, DeviceCommandValue.Number("valve.position", 60));

        harness.LatestState("v").Should().BeOfType<ValveDevice>().Which.Position.Should().Be(20);
        PublishedPairs(harness).Should().Equal(("v/set", "20"));
    }

    [Theory]
    [InlineData("jammed")]
    [InlineData("""{"position":"half"}""")]
    [InlineData("""{ not json""")]
    public async Task A_valve_message_that_says_neither_open_nor_closed_changes_nothing(string payload)
    {
        var harness = await StartWithAsync("valve", "v", PositionValve);
        await ReceiveAsync(harness, "v/state", "40");

        await ReceiveAsync(harness, "v/state", payload);

        harness.RawStates.Should().ContainSingle();
    }

    [Fact]
    public async Task A_humidifier_reports_its_humidity_and_mode()
    {
        var harness = await StartWithAsync("humidifier", "h", Hygrostat);

        await ReceiveAsync(harness, "h/state", "on");
        await ReceiveAsync(harness, "h/mode", "eco");
        await ReceiveAsync(harness, "h/current", "47.5");
        await ReceiveAsync(harness, "h/humidity", "50");

        var humidifier = harness.LatestState("h").Should().BeOfType<HumidifierDevice>().Subject;
        (humidifier.IsOn, humidifier.CurrentHumidity, humidifier.TargetHumidity, humidifier.Mode, humidifier.DeviceClass)
            .Should().Be((true, 47.5, 50, "eco", HumidifierDeviceClassTokens.Dehumidifier));
        humidifier.ReportedKeys.Should().BeEquivalentTo(["humidifier.targetHumidity"]);
    }

    [Fact]
    public async Task A_mode_sent_as_a_json_string_reads_without_its_quotes()
    {
        var harness = await StartWithAsync("humidifier", "h", Hygrostat);

        await ReceiveAsync(harness, "h/mode", "\"eco\"");

        harness.LatestState("h").Should().BeOfType<HumidifierDevice>().Which.Mode.Should().Be("eco");
    }

    public static TheoryData<DeviceCommandValue, string, string> HumidifierCommands() => new()
    {
        { DeviceCommandValue.Toggle("humidifier.isOn", true), "h/set", "on" },
        { DeviceCommandValue.Number("humidifier.targetHumidity", 55), "h/humidity/set", "55" },
        { DeviceCommandValue.OpenEnum("humidifier.mode", "home"), "h/mode/set", "home" },
    };

    [Theory]
    [MemberData(nameof(HumidifierCommands))]
    public async Task A_humidifier_command_goes_to_its_topic(DeviceCommandValue value, string topic, string expected)
    {
        var harness = await StartWithAsync("humidifier", "h", Hygrostat);

        await SendAsync(harness, "h", DeviceType.Humidifier, value);

        PublishedPairs(harness).Should().Equal((topic, expected));
    }

    [Theory]
    [InlineData("eco", true)]
    [InlineData("off", false)]
    [InlineData("\"off\"", false)]
    public async Task A_water_heater_is_on_in_every_mode_but_off(string mode, bool expected)
    {
        var harness = await StartWithAsync("water_heater", "w", WaterHeater);

        await ReceiveAsync(harness, "w/current", "45");
        await ReceiveAsync(harness, "w/temperature", "48.5");
        await ReceiveAsync(harness, "w/mode", mode);

        var heater = harness.LatestState("w").Should().BeOfType<WaterHeaterDevice>().Subject;
        (heater.IsOn, heater.Mode, heater.CurrentTemperature, heater.TargetTemperature).Should().Be((expected, mode.Trim('"'), 45, 48.5));
    }

    public static TheoryData<DeviceCommandValue, string, string> WaterHeaterCommands() => new()
    {
        { DeviceCommandValue.Toggle("waterheater.isOn", false), "w/set", "off" },
        { DeviceCommandValue.Number("waterheater.targetTemperature", 52.5), "w/temperature/set", "52.5" },
        { DeviceCommandValue.OpenEnum("waterheater.mode", "gas"), "w/mode/set", "gas" },
    };

    [Theory]
    [MemberData(nameof(WaterHeaterCommands))]
    public async Task A_water_heater_command_goes_to_its_topic(DeviceCommandValue value, string topic, string expected)
    {
        var harness = await StartWithAsync("water_heater", "w", WaterHeater);

        await SendAsync(harness, "w", DeviceType.WaterHeater, value);

        PublishedPairs(harness).Should().Equal((topic, expected));
    }

    [Fact]
    public async Task A_water_heater_in_fahrenheit_is_shown_and_set_in_celsius()
    {
        var harness = await StartWithAsync("water_heater", "w", """
            {"uniq_id":"w","temp_stat_t":"w/temperature","temp_cmd_t":"w/temperature/set","temp_unit":"F","min_temp":110,"max_temp":140}
            """);

        await ReceiveAsync(harness, "w/temperature", "122");
        await SendAsync(harness, "w", DeviceType.WaterHeater, DeviceCommandValue.Number("waterheater.targetTemperature", 55));

        harness.LatestState("w").Should().BeOfType<WaterHeaterDevice>().Which.TargetTemperature.Should().Be(50);
        PublishedPairs(harness).Should().Equal(("w/temperature/set", "131"));
    }

    [Fact]
    public async Task A_vacuum_reports_its_activity_battery_and_fan_speed()
    {
        var harness = await StartWithAsync("vacuum", "r", Vacuum);

        await ReceiveAsync(harness, "r/state", """{"state":"docked","battery_level":81,"fan_speed":"max"}""");

        var vacuum = harness.LatestState("r").Should().BeOfType<VacuumDevice>().Subject;
        (vacuum.Activity, vacuum.BatteryLevel, vacuum.FanSpeed).Should().Be((VacuumActivityTokens.Docked, 81, "max"));
        vacuum.ReportedKeys.Should().BeEquivalentTo(["vacuum.batteryLevel"]);
    }

    public static TheoryData<DeviceCommandValue, string, string> VacuumCommands() => new()
    {
        { DeviceCommandValue.Enum("vacuum.command", VacuumCommandTokens.Start), "r/set", "start" },
        { DeviceCommandValue.Enum("vacuum.command", VacuumCommandTokens.Pause), "r/set", "pause" },
        { DeviceCommandValue.Enum("vacuum.command", VacuumCommandTokens.Stop), "r/set", "stop" },
        { DeviceCommandValue.Enum("vacuum.command", VacuumCommandTokens.ReturnToBase), "r/set", "return_to_base" },
        { DeviceCommandValue.Enum("vacuum.command", VacuumCommandTokens.Locate), "r/set", "locate" },
        { DeviceCommandValue.OpenEnum("vacuum.fanSpeed", "min"), "r/fan/set", "min" },
    };

    [Theory]
    [MemberData(nameof(VacuumCommands))]
    public async Task A_vacuum_command_goes_to_its_topic(DeviceCommandValue value, string topic, string expected)
    {
        var harness = await StartWithAsync("vacuum", "r", Vacuum);

        await SendAsync(harness, "r", DeviceType.Vacuum, value);

        PublishedPairs(harness).Should().Equal((topic, expected));
    }

    [Fact]
    public async Task A_vacuum_offers_only_the_commands_it_supports()
    {
        var harness = await StartWithAsync("vacuum", "r", """{"uniq_id":"r","stat_t":"r/state","cmd_t":"r/set","sup_feat":["start","stop"]}""");

        var vacuum = harness.Discovered[^1].Should().BeOfType<DiscoveredVacuumDevice>().Subject;
        vacuum.Command!.AllowedValues.Should().BeEquivalentTo([VacuumCommandTokens.Start, VacuumCommandTokens.Stop]);
        (vacuum.FanSpeed, vacuum.BatteryLevel).Should().Be((null, null));
        await FluentActions.Awaiting(() => SendAsync(harness, "r", DeviceType.Vacuum, DeviceCommandValue.Enum("vacuum.command", VacuumCommandTokens.Pause)))
            .Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task A_vacuum_without_a_feature_list_offers_what_home_assistant_assumes()
    {
        var harness = await StartWithAsync("vacuum", "r", """{"uniq_id":"r","stat_t":"r/state","cmd_t":"r/set"}""");

        harness.Discovered[^1].Should().BeOfType<DiscoveredVacuumDevice>().Which.Command!.AllowedValues.Should()
            .BeEquivalentTo([VacuumCommandTokens.Start, VacuumCommandTokens.Stop, VacuumCommandTokens.ReturnToBase]);
    }

    [Theory]
    [InlineData("disarmed", AlarmControlPanelStateTokens.Disarmed)]
    [InlineData("armed_away", AlarmControlPanelStateTokens.ArmedAway)]
    [InlineData("triggered", AlarmControlPanelStateTokens.Triggered)]
    public async Task An_alarm_panel_reports_its_state(string payload, string expected)
    {
        var harness = await StartWithAsync("alarm_control_panel", "a", AlarmPanel);

        await ReceiveAsync(harness, "a/state", payload);

        harness.LatestState("a").Should().BeOfType<AlarmControlPanelDevice>().Which.State.Should().Be(expected);
    }

    [Fact]
    public async Task An_alarm_panel_is_read_only()
    {
        var harness = await StartWithAsync("alarm_control_panel", "a", AlarmPanel);

        harness.Discovered[^1].Should().BeOfType<DiscoveredAlarmControlPanelDevice>().Which.State.IsControllable.Should().BeFalse();
        harness.Warnings.Should().BeEmpty();
        await FluentActions.Awaiting(() => harness.Plugin.SendDeviceCommandAsync("a", "set", """{"a":"DISARM"}""", default)).Should().ThrowAsync<KeyNotFoundException>();
        harness.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task An_alarm_state_reeve_does_not_know_is_not_reported()
    {
        var harness = await StartWithAsync("alarm_control_panel", "a", AlarmPanel);
        await ReceiveAsync(harness, "a/state", "armed_home");

        await ReceiveAsync(harness, "a/state", "None");

        harness.LatestState("a").Should().BeOfType<AlarmControlPanelDevice>().Which.State.Should().Be(AlarmControlPanelStateTokens.ArmedHome);
    }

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
