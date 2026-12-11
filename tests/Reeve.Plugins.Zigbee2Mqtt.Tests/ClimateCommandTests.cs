using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Zigbee2Mqtt;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class ClimateCommandTests
{
    private static Zigbee2MqttPlugin.FlatExpose Numeric(string property, double? min = null, double? max = null) =>
        new() { Type = "numeric", Name = property, Property = property, Access = 7, Min = min, Max = max };

    private static Zigbee2MqttPlugin.FlatExpose Enum(string property, params string[] values) =>
        new() { Type = "enum", Name = property, Property = property, Access = 7, Values = values.ToList() };

    private static Zigbee2MqttPlugin.FlatExpose Text(string property) =>
        new() { Type = "text", Name = property, Property = property, Access = 7 };

    private static DiscoveredClimateDevice Thermostat(params Zigbee2MqttPlugin.FlatExpose[] extra)
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "numeric", Name = "local_temperature", Property = "local_temperature", Access = 5, Unit = "°C" },
            Numeric("occupied_heating_setpoint", 5, 35),
        };
        exposes.AddRange(extra);
        return Zigbee2MqttPlugin.ClassifyAndMapDevice("0xtrv01", "trv", "zigbee2mqtt/trv", exposes)
            .Should().BeOfType<DiscoveredClimateDevice>().Subject;
    }

    private static IReadOnlyDictionary<string, object?> Send(DiscoveredClimateDevice device, params DeviceCommandValue[] values) =>
        Zigbee2MqttCommandTranslator.Translate(new DeviceCommand(DeviceType.Climate, values), device);

    [Fact]
    public void Every_enum_setting_is_sent_under_its_own_property_with_the_wire_token()
    {
        var device = Thermostat(
            Enum("system_mode", "off", "heat", "cool", "auto"),
            Enum("preset", "comfort", "eco"),
            Enum("child_lock", "LOCK", "UNLOCK"),
            Enum("away_mode", "ON", "OFF"),
            Enum("auto_lock", "ON", "OFF"),
            Enum("window_detection", "ON", "OFF"),
            Enum("week", "5+2", "6+1", "7", "per_day"),
            Enum("fan_mode", "auto", "low", "high"),
            Enum("swing_mode", "off", "on"),
            Enum("swing_horizontal", "off", "on"));

        var wire = Send(device,
            DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.Cool),
            DeviceCommandValue.Enum("climate.preset", ClimatePresetTokens.Eco),
            DeviceCommandValue.Enum("climate.childLock", ChildLockTokens.Locked),
            DeviceCommandValue.Enum("climate.awayMode", EnabledDisabledTokens.Enabled),
            DeviceCommandValue.Enum("climate.autoLock", EnabledDisabledTokens.Disabled),
            DeviceCommandValue.Enum("climate.windowDetection", EnabledDisabledTokens.Enabled),
            DeviceCommandValue.Enum("climate.week", ScheduleWeekTokens.WeekdaysWeekend),
            DeviceCommandValue.Enum("climate.fanMode", ClimateFanModeTokens.High),
            DeviceCommandValue.Enum("climate.swingMode", ClimateSwingModeTokens.On),
            DeviceCommandValue.Enum("climate.swingHorizontalMode", ClimateSwingModeTokens.Off));

        wire.Should().Equal(new Dictionary<string, object?>
        {
            ["system_mode"] = "cool",
            ["preset"] = "eco",
            ["child_lock"] = "LOCK",
            ["away_mode"] = "ON",
            ["auto_lock"] = "OFF",
            ["window_detection"] = "ON",
            ["week"] = "5+2",
            ["fan_mode"] = "high",
            ["swing_mode"] = "on",
            ["swing_horizontal"] = "off",
        });
    }

    [Fact]
    public void Every_numeric_setting_is_sent_under_its_own_property()
    {
        var device = Thermostat(
            Numeric("occupied_cooling_setpoint", 16, 30),
            Numeric("local_temperature_calibration", -5, 5),
            Numeric("eco_temperature", 5, 30),
            Numeric("comfort_temperature", 5, 30),
            Numeric("away_preset_temperature", 5, 30),
            Numeric("boost_time", 0, 900),
            Numeric("away_preset_days", 0, 30),
            Numeric("target_humidity", 0, 100));

        var wire = Send(device,
            DeviceCommandValue.Number("climate.heatingSetpoint", 21),
            DeviceCommandValue.Number("climate.coolingSetpoint", 24),
            DeviceCommandValue.Number("climate.localTemperatureCalibration", -1),
            DeviceCommandValue.Number("climate.ecoTemperature", 17),
            DeviceCommandValue.Number("climate.comfortTemperature", 22),
            DeviceCommandValue.Number("climate.awayPresetTemperature", 12),
            DeviceCommandValue.Number("climate.boostTime", 300),
            DeviceCommandValue.Number("climate.awayPresetDays", 4),
            DeviceCommandValue.Number("climate.targetHumidity", 45));

        wire.Keys.Should().BeEquivalentTo(
            "occupied_heating_setpoint", "occupied_cooling_setpoint", "local_temperature_calibration", "eco_temperature",
            "comfort_temperature", "away_preset_temperature", "boost_time", "away_preset_days", "target_humidity");
        wire["occupied_heating_setpoint"].Should().Be(21.0);
        wire["occupied_cooling_setpoint"].Should().Be(24.0);
        wire["target_humidity"].Should().Be(45.0);
        wire["local_temperature_calibration"].Should().Be(-1.0);
        wire["eco_temperature"].Should().Be(17.0);
        wire["comfort_temperature"].Should().Be(22.0);
        wire["away_preset_temperature"].Should().Be(12.0);
        wire["boost_time"].Should().Be(300.0);
        wire["away_preset_days"].Should().Be(4.0);
    }

    [Fact]
    public void The_target_temperature_is_sent_under_the_heating_setpoint_property()
    {
        var wire = Send(Thermostat(), DeviceCommandValue.Number("climate.targetTemperature", 20.5));

        wire.Should().Equal(new Dictionary<string, object?> { ["occupied_heating_setpoint"] = 20.5 });
    }

    [Fact]
    public void The_two_weekly_schedules_are_sent_as_text()
    {
        var device = Thermostat(Text("workdays_schedule"), Text("holidays_schedule"));

        var wire = Send(device,
            DeviceCommandValue.Text("climate.workdaysSchedule", "06:00/21 22:00/17"),
            DeviceCommandValue.Text("climate.holidaysSchedule", "08:00/21"));

        wire.Should().Equal(new Dictionary<string, object?>
        {
            ["workdays_schedule"] = "06:00/21 22:00/17",
            ["holidays_schedule"] = "08:00/21",
        });
    }

    [Fact]
    public void A_setting_the_device_does_not_expose_is_left_out_of_the_command()
    {
        var device = Thermostat(Enum("system_mode", "off", "heat"));

        var wire = Send(device,
            DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.Heat),
            DeviceCommandValue.Enum("climate.preset", ClimatePresetTokens.Eco),
            DeviceCommandValue.Enum("climate.childLock", ChildLockTokens.Locked));

        wire.Keys.Should().Equal("system_mode");
    }
}
