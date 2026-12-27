using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HomeKitController.Canonical;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;
using static Reeve.Plugins.HomeKitController.Model.HapCharacteristicType;

namespace Reeve.Plugins.HomeKitController.Tests;

public sealed class HomeKitDeviceCommandTests
{
    private const long Aid = 2;
    private static readonly DateTimeOffset At = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private static HapAccessory With(string serviceType, params HapCharacteristic[] characteristics) =>
        Hap.Accessory(Aid, "Device", Hap.Service(Aid, 10, serviceType, characteristics));

    private static HomeKitDevice Device(HapAccessory accessory) => Hap.Map(accessory).Single();

    private static HapWrite Write(long iid, double value) => new(new HapCharacteristicId(Aid, iid), HapValue.Of(value));

    private static HapWrite Write(long iid, bool value) => new(new HapCharacteristicId(Aid, iid), HapValue.Of(value));

    private static HapAccessory Lock() => With(HapServiceType.LockMechanism,
        Hap.Char(Aid, 11, LockCurrentState, 1, perms: "pr,ev"), Hap.Char(Aid, 12, LockTargetState, 1));

    [Theory]
    [InlineData(LockStateTokens.Locked, 1)]
    [InlineData(LockStateTokens.Unlocked, 0)]
    public void A_lock_is_commanded_through_its_target_state(string token, int wire)
    {
        Device(Lock()).Translate(DeviceCommand.Single(DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", token)))
            .Should().Equal(Write(12, wire));
    }

    [Fact]
    public void A_lock_offers_only_the_two_states_it_can_be_told_to_reach()
    {
        var accessory = Lock();
        var descriptor = (DiscoveredLockDevice)Device(accessory).Describe(Hap.Values(accessory));
        var jam = () => Device(accessory).Translate(DeviceCommand.Single(DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Jammed)));

        descriptor.LockState.AllowedValues.Should().Equal(LockStateTokens.Locked, LockStateTokens.Unlocked);
        descriptor.LockState.IsControllable.Should().BeTrue();
        jam.Should().Throw<NotSupportedException>();
    }

    [Theory]
    [InlineData(CoverStateTokens.Open, 0)]
    [InlineData(CoverStateTokens.Close, 1)]
    public void A_garage_door_is_commanded_through_its_target_state(string token, int wire)
    {
        var accessory = With(HapServiceType.GarageDoorOpener,
            Hap.Char(Aid, 11, CurrentDoorState, 1, perms: "pr,ev"),
            Hap.Char(Aid, 12, TargetDoorState, 1),
            Hap.Char(Aid, 13, ObstructionDetected, false, "bool", "pr,ev"));
        var device = Device(accessory);

        var descriptor = (DiscoveredCoverDevice)device.Describe(Hap.Values(accessory));
        var stop = () => device.Translate(DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Enum("cover.state", CoverStateTokens.Stop)));

        device.Translate(DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Enum("cover.state", token))).Should().Equal(Write(12, wire));
        descriptor.Position!.IsControllable.Should().BeFalse();
        descriptor.UnmappedProperties!.Select(property => property.Key).Should().Contain("homekit.obstructionDetected");
        stop.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void A_window_covering_that_can_hold_stops_and_moves_to_a_position()
    {
        var accessory = With(HapServiceType.WindowCovering,
            Hap.Char(Aid, 11, CurrentPosition, 30, perms: "pr,ev"),
            Hap.Char(Aid, 12, TargetPosition, 30),
            Hap.Char(Aid, 13, PositionState, 1, perms: "pr,ev"),
            Hap.Char(Aid, 14, HoldPosition, null, "bool", "pw"));
        var device = Device(accessory);

        device.Translate(DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Enum("cover.state", CoverStateTokens.Stop)))
            .Should().Equal(Write(14, true));
        device.Translate(DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Enum("cover.state", CoverStateTokens.Open)))
            .Should().Equal(Write(12, 100));
        device.Translate(DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Number("cover.position", 140)))
            .Should().Equal(Write(12, 100));
        ((CoverDevice)device.BuildState(Hap.Values(accessory), online: true, At)!).State.Should().Be(CoverStateTokens.Opening);
    }

    [Fact]
    public void A_blind_without_a_tilt_range_refuses_a_tilt_command()
    {
        var accessory = With(HapServiceType.WindowCovering,
            Hap.Char(Aid, 12, TargetPosition, 30), Hap.Char(Aid, 15, TargetHorizontalTiltAngle, 0, "int"));

        var act = () => Device(accessory).Translate(DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Number("cover.tiltPercent", 50)));

        act.Should().Throw<NotSupportedException>().WithMessage("*tilt range*");
    }

    [Fact]
    public void A_fan_declares_and_accepts_swing_and_direction()
    {
        var accessory = With(HapServiceType.FanV2,
            Hap.Char(Aid, 11, Active, 1),
            Hap.Char(Aid, 12, RotationSpeed, 50, "float", "pr,pw,ev", 0, 100, 1),
            Hap.Char(Aid, 13, SwingMode, 0),
            Hap.Char(Aid, 14, RotationDirection, 1));
        var device = Device(accessory);

        var descriptor = (DiscoveredFanDevice)device.Describe(Hap.Values(accessory));
        var state = (FanDevice)device.BuildState(Hap.Values(accessory), online: true, At)!;
        var writes = device.Translate(new DeviceCommand(DeviceType.Fan,
        [
            DeviceCommandValue.Toggle("fan.oscillating", true),
            DeviceCommandValue.Enum("fan.direction", FanDirectionTokens.Forward),
        ]));

        descriptor.Direction!.AllowedValues.Should().Equal(FanDirectionTokens.Forward, FanDirectionTokens.Reverse);
        descriptor.Oscillating!.IsControllable.Should().BeTrue();
        state.Direction.Should().Be(FanDirectionTokens.Reverse);
        state.Oscillating.Should().BeFalse();
        writes.Should().Equal(Write(13, 1), Write(14, 0));
    }

    [Fact]
    public void A_valve_opens_through_its_active_characteristic()
    {
        var accessory = With(HapServiceType.Valve, Hap.Char(Aid, 11, Active, 0), Hap.Char(Aid, 12, InUse, 0, perms: "pr,ev"));

        Device(accessory).Translate(DeviceCommand.Single(DeviceType.Valve, DeviceCommandValue.Toggle("valve.isOpen", true)))
            .Should().Equal(Write(11, 1));
        ((DiscoveredValveDevice)Device(accessory).Describe(Hap.Values(accessory))).IsOpen.IsControllable.Should().BeTrue();
    }

    [Theory]
    [InlineData(0, AlarmControlPanelStateTokens.ArmedHome)]
    [InlineData(1, AlarmControlPanelStateTokens.ArmedAway)]
    [InlineData(2, AlarmControlPanelStateTokens.ArmedNight)]
    [InlineData(3, AlarmControlPanelStateTokens.Disarmed)]
    public void An_alarm_mode_reads_and_writes_the_same_wire_value(int wire, string token)
    {
        var accessory = With(HapServiceType.SecuritySystem,
            Hap.Char(Aid, 11, SecuritySystemCurrentState, wire, perms: "pr,ev"), Hap.Char(Aid, 12, SecuritySystemTargetState, 3));
        var device = Device(accessory);

        ((AlarmControlPanelDevice)device.BuildState(Hap.Values(accessory), online: true, At)!).State.Should().Be(token);
        device.Translate(DeviceCommand.Single(DeviceType.AlarmControlPanel, DeviceCommandValue.Enum("alarmControlPanel.state", token)))
            .Should().Equal(Write(12, wire));
    }

    [Fact]
    public void A_colour_given_as_red_green_and_blue_is_written_as_hue_and_saturation()
    {
        var accessory = With(HapServiceType.Lightbulb,
            Hap.Char(Aid, 11, On, true, "bool"),
            Hap.Char(Aid, 12, Hue, 120, "float", "pr,pw,ev", 0, 360, 1),
            Hap.Char(Aid, 13, Saturation, 100, "float", "pr,pw,ev", 0, 100, 1));
        var device = Device(accessory);

        var state = (LightDevice)device.BuildState(Hap.Values(accessory), online: true, At)!;
        var writes = device.Translate(DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Color("light.color", new ColorValue(0, 0, 255))));

        (state.Color!.Red, state.Color.Green, state.Color.Blue).Should().Be((0, 255, 0));
        writes.Should().Equal(Write(11, true), Write(12, 240), Write(13, 100));
    }

    [Fact]
    public void Smoke_and_carbon_monoxide_of_one_accessory_are_one_read_only_detector()
    {
        var accessory = Hap.Accessory(Aid, "Alarm",
            Hap.Service(Aid, 10, HapServiceType.SmokeSensor,
                Hap.Char(Aid, 11, SmokeDetected, 1, perms: "pr,ev"), Hap.Char(Aid, 12, StatusLowBattery, 1, perms: "pr,ev")),
            Hap.Service(Aid, 20, HapServiceType.CarbonMonoxideSensor,
                Hap.Char(Aid, 21, CarbonMonoxideDetected, 0, perms: "pr,ev"), Hap.Char(Aid, 22, CarbonMonoxideLevel, 7, "float", "pr,ev")));
        var device = Device(accessory);

        var descriptor = (DiscoveredSmokeCoDetectorDevice)device.Describe(Hap.Values(accessory));
        var state = (SmokeCoDetectorDevice)device.BuildState(Hap.Values(accessory), online: true, At)!;
        var silence = () => device.Translate(DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", false)));

        descriptor.Smoke!.IsControllable.Should().BeFalse();
        descriptor.CoPpm.Should().NotBeNull();
        (state.SmokeDetected, state.CoDetected, state.CoPpm, state.BatteryLow).Should().Be((true, false, 7, true));
        silence.Should().Throw<NotSupportedException>();
    }

    [Theory]
    [InlineData(0, "unknown")]
    [InlineData(5, "poor")]
    [InlineData(9, null)]
    public void An_air_quality_grade_outside_the_known_five_is_absent(int grade, string? expected)
    {
        var accessory = With(HapServiceType.AirQualitySensor,
            Hap.Char(Aid, 11, AirQuality, grade, perms: "pr,ev"), Hap.Char(Aid, 12, StatusTampered, 1, perms: "pr,ev"));
        var device = Device(accessory);

        var state = (SensorDevice)device.BuildState(Hap.Values(accessory), online: true, At)!;

        state.UnmappedProperties!.Single(property => property.Key == "homekit.airQuality").CurrentValue.Should().Be(expected);
        state.TamperDetected.Should().BeTrue();
        device.Describe(Hap.Values(accessory)).UnmappedProperties!.Select(property => property.Key).Should().Contain("homekit.airQuality");
    }

    private static HapAccessory Lamp(string powerPerms = "pr,pw,ev") => With(HapServiceType.Lightbulb,
        Hap.Char(Aid, 11, On, false, "bool", powerPerms), Hap.Char(Aid, 12, Brightness, 40, "int", "pr,pw,ev", 0, 100, 1));

    [Fact]
    public void A_level_set_on_a_lamp_that_is_off_turns_it_on_and_level_zero_turns_it_off()
    {
        var lamp = Device(Lamp());

        lamp.Translate(DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Number("light.brightness", 60)))
            .Should().Equal(Write(11, true), Write(12, 60));
        lamp.Translate(DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Number("light.brightness", 0)))
            .Should().Equal(Write(11, false));
    }

    [Fact]
    public void A_level_sent_with_the_lamp_switched_off_leaves_it_off()
    {
        Device(Lamp()).Translate(new DeviceCommand(DeviceType.Light,
            [DeviceCommandValue.Toggle("light.isOn", false), DeviceCommandValue.Number("light.brightness", 60)]))
            .Should().Equal(Write(11, false), Write(12, 60));
    }

    [Fact]
    public void A_lamp_whose_power_cannot_be_written_still_takes_a_level()
    {
        Device(Lamp("pr,ev")).Translate(DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Number("light.brightness", 60)))
            .Should().Equal(Write(12, 60));
    }

    [Fact]
    public void Level_zero_with_a_colour_turns_the_lamp_off_and_still_sets_the_colour()
    {
        var lamp = Device(With(HapServiceType.Lightbulb,
            Hap.Char(Aid, 11, On, true, "bool"),
            Hap.Char(Aid, 12, Brightness, 40, "int", "pr,pw,ev", 0, 100, 1),
            Hap.Char(Aid, 13, Hue, 0, "float", "pr,pw,ev", 0, 360, 1),
            Hap.Char(Aid, 14, Saturation, 0, "float", "pr,pw,ev", 0, 100, 1)));

        lamp.Translate(new DeviceCommand(DeviceType.Light,
            [DeviceCommandValue.Number("light.brightness", 0), DeviceCommandValue.Color("light.color", new ColorValue(0, 0, 255))]))
            .Should().Equal(Write(11, false), Write(13, 240), Write(14, 100));
    }
}
