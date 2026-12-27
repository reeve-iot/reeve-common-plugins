using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HomeKitController.Canonical;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;
using static Reeve.Plugins.HomeKitController.Model.HapCharacteristicType;

namespace Reeve.Plugins.HomeKitController.Tests;

public sealed class HomeKitMappingTests
{
    private static readonly DateTimeOffset At = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private static T State<T>(HapAccessory accessory) where T : CanonicalDevice =>
        (T)Hap.Map(accessory).Single().BuildState(Hap.Values(accessory), online: true, At)!;

    private static HapAccessory Lock(object? current, object? target) =>
        Hap.Accessory(2, "Door", Hap.Service(2, 10, HapServiceType.LockMechanism,
            Hap.Char(2, 11, LockCurrentState, current, perms: "pr,ev"),
            Hap.Char(2, 12, LockTargetState, target)));

    [Theory]
    [InlineData(0, 0, LockStateTokens.Unlocked)]
    [InlineData(1, 1, LockStateTokens.Locked)]
    [InlineData(0, 1, LockStateTokens.Locking)]
    [InlineData(1, 0, LockStateTokens.Unlocking)]
    [InlineData(2, 1, LockStateTokens.Jammed)]
    [InlineData(3, 0, LockStateTokens.Unknown)]
    public void A_lock_reports_where_it_is_and_where_it_is_heading(int current, int target, string expected)
    {
        State<LockDevice>(Lock(current, target)).LockState.Should().Be(expected);
    }

    [Fact]
    public void A_lock_whose_state_was_never_read_publishes_nothing()
    {
        var accessory = Lock(null, 1);

        Hap.Map(accessory).Single().BuildState(Hap.Values(accessory), online: true, At).Should().BeNull();
    }

    [Fact]
    public void A_device_keeps_the_same_source_id_for_the_same_accessory_and_service()
    {
        var device = Hap.Map(Lock(1, 1)).Single();

        device.SourceId.Should().Be("homekit:aabbccddeeff:2:10");
        device.Id.Should().Be(Hap.Map(Lock(0, 0)).Single().Id);
    }

    [Fact]
    public void A_tilt_range_that_ends_at_zero_is_read_and_written_from_its_closed_end()
    {
        var accessory = Hap.Accessory(3, "Blind", Hap.Service(3, 10, HapServiceType.WindowCovering,
            Hap.Char(3, 11, CurrentPosition, 0, perms: "pr,ev"),
            Hap.Char(3, 12, TargetPosition, 0),
            Hap.Char(3, 13, PositionState, 0, perms: "pr,ev"),
            Hap.Char(3, 14, CurrentVerticalTiltAngle, -45, "int", "pr,ev", -90, 0),
            Hap.Char(3, 15, TargetVerticalTiltAngle, -45, "int", "pr,pw,ev", -90, 0)));
        var device = Hap.Map(accessory).Single();

        var state = (CoverDevice)device.BuildState(Hap.Values(accessory), online: true, At)!;
        var writes = device.Translate(DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Number("cover.tiltPercent", 25)));

        state.TiltPercent.Should().Be(50);
        state.State.Should().Be(CoverStateTokens.Closing);
        state.Moving.Should().BeTrue();
        writes.Should().Equal(new HapWrite(new HapCharacteristicId(3, 15), HapValue.Of(-22d)));
    }

    [Fact]
    public void A_cover_without_a_hold_characteristic_does_not_offer_or_accept_stop()
    {
        var accessory = Hap.Accessory(3, "Blind", Hap.Service(3, 10, HapServiceType.WindowCovering,
            Hap.Char(3, 11, CurrentPosition, 100, perms: "pr,ev"),
            Hap.Char(3, 12, TargetPosition, 100),
            Hap.Char(3, 13, PositionState, 2, perms: "pr,ev")));
        var device = Hap.Map(accessory).Single();

        var descriptor = (DiscoveredCoverDevice)device.Describe(Hap.Values(accessory));
        var stop = () => device.Translate(DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Enum("cover.state", CoverStateTokens.Stop)));

        descriptor.StateControl!.AllowedValues.Should().Equal(CoverStateTokens.Open, CoverStateTokens.Close);
        descriptor.TiltPercent.Should().BeNull();
        stop.Should().Throw<NotSupportedException>();
        device.Translate(DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Enum("cover.state", CoverStateTokens.Close)))
            .Should().Equal(new HapWrite(new HapCharacteristicId(3, 12), HapValue.Of(0d)));
    }

    [Theory]
    [InlineData(0, CoverStateTokens.Open, false)]
    [InlineData(1, CoverStateTokens.Close, false)]
    [InlineData(2, CoverStateTokens.Opening, true)]
    [InlineData(3, CoverStateTokens.Closing, true)]
    [InlineData(4, CoverStateTokens.Stop, false)]
    public void A_garage_door_reports_its_door_state_and_no_position(int current, string expected, bool moving)
    {
        var state = State<CoverDevice>(Hap.Accessory(4, "Garage", Hap.Service(4, 10, HapServiceType.GarageDoorOpener,
            Hap.Char(4, 11, CurrentDoorState, current, perms: "pr,ev"),
            Hap.Char(4, 12, TargetDoorState, 1),
            Hap.Char(4, 13, ObstructionDetected, true, "bool", "pr,ev"))));

        state.State.Should().Be(expected);
        state.Moving.Should().Be(moving);
        state.Position.Should().BeNull();
        state.UnmappedProperties!.Single(property => property.Key == "homekit.obstructionDetected").CurrentValue.Should().Be("True");
    }

    [Fact]
    public void A_fan_with_three_speeds_maps_them_onto_the_percent_scale_both_ways()
    {
        var accessory = Hap.Accessory(5, "Fan", Hap.Service(5, 10, HapServiceType.Fan,
            Hap.Char(5, 11, On, true, "bool"),
            Hap.Char(5, 12, RotationSpeed, 2, "float", "pr,pw,ev", 0, 3, 1)));
        var device = Hap.Map(accessory).Single();

        var state = (FanDevice)device.BuildState(Hap.Values(accessory), online: true, At)!;
        var full = device.Translate(DeviceCommand.Single(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 100)));
        var off = device.Translate(DeviceCommand.Single(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 0)));

        state.Percent.Should().Be(66);
        full.Should().Equal(new HapWrite(new HapCharacteristicId(5, 12), HapValue.Of(3d)));
        off.Should().Equal(new HapWrite(new HapCharacteristicId(5, 11), HapValue.Of(false)));
    }

    [Fact]
    public void A_thermostat_offers_only_the_modes_its_accessory_allows()
    {
        var accessory = Hap.Accessory(6, "Heating", Hap.Service(6, 10, HapServiceType.Thermostat,
            Hap.Char(6, 11, CurrentHeatingCoolingState, 0, perms: "pr,ev"),
            Hap.Char(6, 12, TargetHeatingCoolingState, 7, valid: [0, 1]),
            Hap.Char(6, 13, CurrentTemperature, 20.5, "float", "pr,ev"),
            Hap.Char(6, 14, TargetTemperature, 21, "float", "pr,pw,ev", 10, 30, 0.5)));
        var device = Hap.Map(accessory).Single();

        var descriptor = (DiscoveredClimateDevice)device.Describe(Hap.Values(accessory));
        var state = (ClimateDevice)device.BuildState(Hap.Values(accessory), online: true, At)!;
        var cool = () => device.Translate(DeviceCommand.Single(DeviceType.Climate, DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.Cool)));

        descriptor.Mode!.AllowedValues.Should().Equal(ClimateModeTokens.SystemOff, ClimateModeTokens.Heat);
        descriptor.TargetTemperature.Should().BeEquivalentTo(
            new DiscoveredNumericFeature("target_temperature", "Target temperature", true, 10, 30, 0.5, "°C"));
        descriptor.HeatingSetpoint.Should().BeNull();
        state.Mode.Should().BeNull();
        state.RunningState.Should().Be(ClimateRunningStateTokens.Idle);
        state.CurrentTemperature.Should().Be(20.5);
        cool.Should().Throw<NotSupportedException>();
        device.Translate(DeviceCommand.Single(DeviceType.Climate, DeviceCommandValue.Number("climate.targetTemperature", 44.26)))
            .Should().Equal(new HapWrite(new HapCharacteristicId(6, 14), HapValue.Of(30d)));
    }

    [Fact]
    public void A_light_keeps_colour_temperature_inside_the_lamp_range()
    {
        var accessory = Hap.Accessory(7, "Lamp", Hap.Service(7, 10, HapServiceType.Lightbulb,
            Hap.Char(7, 11, On, false, "bool"),
            Hap.Char(7, 12, Brightness, 40, "int", "pr,pw,ev", 0, 100, 1),
            Hap.Char(7, 13, ColorTemperature, 400, "uint32", "pr,pw,ev", 153, 500, 1)));
        var device = Hap.Map(accessory).Single();

        var descriptor = (DiscoveredLightDevice)device.Describe(Hap.Values(accessory));
        var writes = device.Translate(new DeviceCommand(DeviceType.Light,
        [
            DeviceCommandValue.Toggle("light.isOn", true),
            DeviceCommandValue.Number("light.brightness", 0),
            DeviceCommandValue.Number("light.colorTemperature", 10000),
        ]));

        descriptor.ColorTemperature!.MinValue.Should().Be(2000);
        descriptor.ColorTemperature.MaxValue.Should().Be(6536);
        ((LightDevice)device.BuildState(Hap.Values(accessory), online: true, At)!).ColorTemperature.Should().Be(2500);
        writes.Should().BeEquivalentTo(new[]
        {
            new HapWrite(new HapCharacteristicId(7, 11), HapValue.Of(true)),
            new HapWrite(new HapCharacteristicId(7, 12), HapValue.Of(1d)),
            new HapWrite(new HapCharacteristicId(7, 13), HapValue.Of(153d)),
        });
    }

    [Fact]
    public void A_light_that_cannot_be_written_is_declared_read_only_and_refuses_commands()
    {
        var accessory = Hap.Accessory(7, "Indicator", Hap.Service(7, 10, HapServiceType.Lightbulb,
            Hap.Char(7, 11, On, true, "bool", "pr,ev")));
        var device = Hap.Map(accessory).Single();

        var act = () => device.Translate(DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", false)));

        ((DiscoveredLightDevice)device.Describe(Hap.Values(accessory))).State.IsControllable.Should().BeFalse();
        act.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void Switches_of_one_accessory_become_channels_numbered_by_their_service()
    {
        var accessory = Hap.Accessory(8, "Panel",
            Hap.Service(8, 8, HapServiceType.Switch, Hap.Char(8, 9, On, true, "bool"), Hap.Char(8, 10, Name, "Porch", "string", "pr")),
            Hap.Service(8, 12, HapServiceType.Switch, Hap.Char(8, 13, On, false, "bool")));
        var device = Hap.Map(accessory).Single();

        var descriptor = (DiscoveredSwitchDevice)device.Describe(Hap.Values(accessory));
        var state = (SwitchDevice)device.BuildState(Hap.Values(accessory), online: true, At)!;
        var writes = device.Translate(DeviceCommand.Single(DeviceType.Switch, DeviceCommandValue.Toggle("switch.channels[12].isOn", true)));

        descriptor.Channels.Select(channel => (channel.Index, channel.Name, channel.StateKey)).Should().Equal(
            (8, "Porch", "switch.channels[8].isOn"),
            (12, "Switch 12", "switch.channels[12].isOn"));
        state.Channels.Should().Equal(new SwitchChannel(8, true, "Porch"), new SwitchChannel(12, false, "Switch 12"));
        writes.Should().Equal(new HapWrite(new HapCharacteristicId(8, 13), HapValue.Of(true)));
    }

    [Fact]
    public void A_reading_the_accessory_did_not_give_stays_absent_instead_of_zero()
    {
        var accessory = new HapAccessory(9,
        [
            Hap.Information(9, "Probe"),
            Hap.Service(9, 10, HapServiceType.TemperatureSensor, Hap.Char(9, 11, CurrentTemperature, null, "float", "pr,ev")),
            Hap.Service(9, 12, HapServiceType.ContactSensor,
                Hap.Char(9, 13, ContactSensorState, 0, perms: "pr,ev"),
                Hap.Char(9, 14, StatusLowBattery, 1, perms: "pr,ev")),
            Hap.Service(9, 20, HapServiceType.Battery,
                Hap.Char(9, 21, BatteryLevel, 12, perms: "pr,ev"),
                Hap.Char(9, 22, StatusLowBattery, 0, perms: "pr,ev")),
        ]);

        var descriptor = (DiscoveredSensorDevice)Hap.Map(accessory).Single().Describe(Hap.Values(accessory));
        var state = State<SensorDevice>(accessory);

        descriptor.Temperature.Should().NotBeNull();
        descriptor.Humidity.Should().BeNull();
        state.Temperature.Should().BeNull();
        state.ContactOpen.Should().BeFalse();
        state.BatteryLevel.Should().Be(12);
        state.BatteryLow.Should().BeTrue();
        state.LastUpdateUtc.Should().Be(At);
    }

    [Fact]
    public void Services_outside_the_supported_set_create_no_device()
    {
        var accessory = Hap.Accessory(10, "Television",
            Hap.Service(10, 10, "D8", Hap.Char(10, 11, Active, 1)),
            Hap.Service(10, 20, HapServiceType.Battery, Hap.Char(10, 21, BatteryLevel, 50, perms: "pr,ev")));

        Hap.Map(accessory).Should().BeEmpty();
    }

    [Theory]
    [InlineData(1, 1, ValveStateTokens.Stopped, true)]
    [InlineData(1, 0, ValveStateTokens.Opening, true)]
    [InlineData(0, 1, ValveStateTokens.Closing, false)]
    public void A_valve_is_open_when_active_and_in_transition_until_water_follows(int active, int inUse, string expected, bool open)
    {
        var state = State<ValveDevice>(Hap.Accessory(11, "Tap", Hap.Service(11, 10, HapServiceType.Valve,
            Hap.Char(11, 11, Active, active),
            Hap.Char(11, 12, InUse, inUse, perms: "pr,ev"))));

        state.IsOpen.Should().Be(open);
        state.State.Should().Be(expected);
    }

    [Fact]
    public void A_triggered_alarm_is_reported_but_cannot_be_commanded()
    {
        var accessory = Hap.Accessory(12, "Alarm", Hap.Service(12, 10, HapServiceType.SecuritySystem,
            Hap.Char(12, 11, SecuritySystemCurrentState, 4, perms: "pr,ev"),
            Hap.Char(12, 12, SecuritySystemTargetState, 1, valid: [1, 3])));
        var device = Hap.Map(accessory).Single();

        var descriptor = (DiscoveredAlarmControlPanelDevice)device.Describe(Hap.Values(accessory));
        var trigger = () => device.Translate(DeviceCommand.Single(DeviceType.AlarmControlPanel,
            DeviceCommandValue.Enum("alarmcontrolpanel.state", AlarmControlPanelStateTokens.Triggered)));

        State<AlarmControlPanelDevice>(accessory).State.Should().Be(AlarmControlPanelStateTokens.Triggered);
        descriptor.State.AllowedValues.Should().Equal(AlarmControlPanelStateTokens.ArmedAway, AlarmControlPanelStateTokens.Disarmed);
        trigger.Should().Throw<NotSupportedException>().WithMessage("*cannot be set to*");
    }

    [Theory]
    [InlineData(0, ClimateRunningStateTokens.Idle)]
    [InlineData(1, ClimateRunningStateTokens.Heat)]
    public void A_thermostat_that_is_switched_off_is_idle_whatever_it_claims_to_be_doing(int target, string expected)
    {
        var accessory = Hap.Accessory(6, "Radiator", Hap.Service(6, 10, HapServiceType.Thermostat,
            Hap.Char(6, 11, CurrentHeatingCoolingState, 1, perms: "pr,ev"),
            Hap.Char(6, 12, TargetHeatingCoolingState, target)));

        State<ClimateDevice>(accessory).RunningState.Should().Be(expected);
    }
}
