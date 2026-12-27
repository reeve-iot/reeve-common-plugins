using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HomeKitController.IntegrationTests;

public sealed class PairedAccessoryTests(PairedAccessoryFixture fixture) : IClassFixture<PairedAccessoryFixture>
{
    private HapSimulatorFixture Simulator => fixture.Simulator;

    [Fact]
    public void Every_supported_service_of_the_bridge_becomes_a_device()
    {
        var host = fixture.Ready();

        host.Sink.Discovered.Select(device => (device.GetType().Name, device.FriendlyName)).Should().BeEquivalentTo(new[]
        {
            (nameof(DiscoveredLightDevice), "Color Lamp"),
            (nameof(DiscoveredLightDevice), "White Lamp"),
            (nameof(DiscoveredLightDevice), "Plain Lamp"),
            (nameof(DiscoveredOutletDevice), "Power Strip"),
            (nameof(DiscoveredSwitchDevice), "Wall Switch"),
            (nameof(DiscoveredClimateDevice), "Thermostat"),
            (nameof(DiscoveredSensorDevice), "Climate Sensor"),
            (nameof(DiscoveredSensorDevice), "Hall Motion"),
            (nameof(DiscoveredSensorDevice), "Door Contact"),
            (nameof(DiscoveredSensorDevice), "Leak Sensor"),
            (nameof(DiscoveredSensorDevice), "Air Monitor"),
            (nameof(DiscoveredSmokeCoDetectorDevice), "Smoke Alarm"),
            (nameof(DiscoveredLockDevice), "Front Door"),
            (nameof(DiscoveredCoverDevice), "Blind"),
            (nameof(DiscoveredCoverDevice), "Garage"),
            (nameof(DiscoveredFanDevice), "Ceiling Fan"),
            (nameof(DiscoveredFanDevice), "Desk Fan"),
            (nameof(DiscoveredValveDevice), "Sprinkler"),
            (nameof(DiscoveredAlarmControlPanelDevice), "Alarm"),
        });
        host.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public void A_light_declares_only_what_its_service_carries()
    {
        var host = fixture.Ready();

        var color = host.Discovered<DiscoveredLightDevice>("Color Lamp");
        color.Brightness.Should().NotBeNull();
        color.Color.Should().NotBeNull();
        color.ColorTemperature.Should().BeNull();

        var white = host.Discovered<DiscoveredLightDevice>("White Lamp");
        white.Color.Should().BeNull();
        white.ColorTemperature!.MinValue.Should().BeLessThan(white.ColorTemperature.MaxValue!.Value);

        var plain = host.Discovered<DiscoveredLightDevice>("Plain Lamp");
        plain.Brightness.Should().BeNull();
        plain.State.IsControllable.Should().BeTrue();
    }

    [Fact]
    public void Sensors_of_one_accessory_report_as_one_device_with_its_battery()
    {
        var host = fixture.Ready();

        var sensor = host.Latest<SensorDevice>("Climate Sensor")!;
        sensor.Temperature.Should().Be(22.5);
        sensor.Humidity.Should().Be(51);
        sensor.Illuminance.Should().Be(320.5);
        sensor.BatteryLevel.Should().Be(87);
        sensor.BatteryLow.Should().BeFalse();
        sensor.MotionDetected.Should().BeNull();

        var contact = host.Latest<SensorDevice>("Door Contact")!;
        contact.ContactOpen.Should().BeTrue();
        contact.BatteryLow.Should().BeTrue();
        contact.TamperDetected.Should().BeFalse();

        var air = host.Latest<SensorDevice>("Air Monitor")!;
        air.Pm25.Should().Be(12);
        air.Pm10.Should().Be(20);
        air.Voc.Should().Be(150);
        air.Co2.Should().Be(640);
        air.UnmappedProperties!.Single(property => property.Key == "homekit.airQuality").CurrentValue.Should().Be("good");
    }

    [Fact]
    public void The_first_state_of_each_actuator_matches_the_accessory()
    {
        var host = fixture.Ready();

        var thermostat = host.Sink.CanonicalStateChanges.Select(change => change.State).OfType<ClimateDevice>().First();
        thermostat.Mode.Should().Be(ClimateModeTokens.Heat);
        thermostat.RunningState.Should().Be(ClimateRunningStateTokens.Heat);
        thermostat.CurrentTemperature.Should().Be(19.5);
        thermostat.TargetTemperature.Should().Be(21.0);
        thermostat.HeatingSetpoint.Should().Be(18.0);
        thermostat.CoolingSetpoint.Should().Be(25.0);
        thermostat.CurrentHumidity.Should().Be(45);

        var strip = host.Sink.CanonicalStateChanges.Select(change => change.State).OfType<OutletDevice>().First();
        strip.Channels.Select(channel => (channel.Label, channel.IsOn)).Should().BeEquivalentTo(new[]
        {
            ("Left Socket", true),
            ("Right Socket", false),
        });

        var smoke = host.Sink.CanonicalStateChanges.Select(change => change.State).OfType<SmokeCoDetectorDevice>().First();
        smoke.SmokeDetected.Should().BeFalse();
        smoke.CoDetected.Should().BeFalse();
        smoke.CoPpm.Should().Be(3);

        var information = host.Sink.CanonicalStateChanges.Select(change => change.State).OfType<LightDevice>().First().UnmappedProperties!;
        information.Single(property => property.Key == "homekit.manufacturer").CurrentValue.Should().Be("Reeve Test");
        information.Single(property => property.Key == "homekit.firmwareRevision").CurrentValue.Should().Be("1.2.3");
    }

    [Fact]
    public async Task A_light_command_reaches_the_accessory_and_comes_back_as_state()
    {
        var host = fixture.Ready();

        await host.SendAsync("Color Lamp", new DeviceCommand(DeviceType.Light,
        [
            DeviceCommandValue.Toggle("light.isOn", true),
            DeviceCommandValue.Number("light.brightness", 55),
            DeviceCommandValue.Color("light.color", new ColorValue(0, 0, 255)),
        ]));

        (await Simulator.ValueAsync("Color Lamp", "light", "On")).GetBoolean().Should().BeTrue();
        (await Simulator.ValueAsync("Color Lamp", "light", "Brightness")).GetInt32().Should().Be(55);
        (await Simulator.ValueAsync("Color Lamp", "light", "Hue")).GetDouble().Should().Be(240);
        (await Simulator.ValueAsync("Color Lamp", "light", "Saturation")).GetDouble().Should().Be(100);

        var state = await host.WaitForAsync<LightDevice>("Color Lamp", light => light.IsOn && light.Brightness == 55);
        state.Color.Should().BeEquivalentTo(new ColorValue(0, 0, 255, ColorModel.HueSaturation, 240, 100));
    }

    [Fact]
    public async Task A_colour_temperature_in_kelvin_is_written_in_mireds()
    {
        var host = fixture.Ready();

        await host.SendAsync("White Lamp", DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Number("light.colorTemperature", 2700)));

        (await Simulator.ValueAsync("White Lamp", "light", "ColorTemperature")).GetInt32().Should().Be(370);
        await host.WaitForAsync<LightDevice>("White Lamp", light => light.ColorTemperature == 2703);
    }

    [Fact]
    public async Task One_outlet_of_a_strip_switches_without_touching_the_other()
    {
        var host = fixture.Ready();
        var strip = host.Discovered<DiscoveredOutletDevice>("Power Strip");
        var right = strip.Channels.Single(channel => channel.Name == "Right Socket");

        await host.SendAsync("Power Strip", DeviceCommand.Single(DeviceType.Outlet, DeviceCommandValue.Toggle(right.StateKey, true)));

        (await Simulator.ValueAsync("Power Strip", "right", "On")).GetBoolean().Should().BeTrue();
        (await Simulator.ValueAsync("Power Strip", "left", "On")).GetBoolean().Should().BeTrue();
        await host.WaitForAsync<OutletDevice>("Power Strip", outlet => outlet.Channels.All(channel => channel.IsOn));
    }

    [Fact]
    public async Task A_wall_switch_turns_on()
    {
        var host = fixture.Ready();
        var channel = host.Discovered<DiscoveredSwitchDevice>("Wall Switch").Channels.Single();

        await host.SendAsync("Wall Switch", DeviceCommand.Single(DeviceType.Switch, DeviceCommandValue.Toggle(channel.StateKey, true)));

        (await Simulator.ValueAsync("Wall Switch", "switch", "On")).GetBoolean().Should().BeTrue();
        await host.WaitForAsync<SwitchDevice>("Wall Switch", device => device.Channels.Single().IsOn);
    }

    [Fact]
    public async Task A_thermostat_takes_mode_and_setpoint_in_one_command()
    {
        var host = fixture.Ready();

        await host.SendAsync("Thermostat", new DeviceCommand(DeviceType.Climate,
        [
            DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.Cool),
            DeviceCommandValue.Number("climate.targetTemperature", 23.5),
        ]));

        (await Simulator.ValueAsync("Thermostat", "thermostat", "TargetHeatingCoolingState")).GetInt32().Should().Be(2);
        (await Simulator.ValueAsync("Thermostat", "thermostat", "TargetTemperature")).GetDouble().Should().Be(23.5);
        await host.WaitForAsync<ClimateDevice>("Thermostat",
            climate => climate.Mode == ClimateModeTokens.Cool && climate.TargetTemperature == 23.5);
    }

    [Fact]
    public async Task A_lock_unlocks_and_reports_the_state_the_accessory_reaches()
    {
        var host = fixture.Ready();

        await host.SendAsync("Front Door", DeviceCommand.Single(DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Unlocked)));

        (await Simulator.ValueAsync("Front Door", "lock", "LockTargetState")).GetInt32().Should().Be(0);
        await host.WaitForAsync<LockDevice>("Front Door", door => door.LockState == LockStateTokens.Unlocked);
    }

    [Fact]
    public async Task A_blind_moves_to_a_position_tilts_and_holds()
    {
        var host = fixture.Ready();

        await host.SendAsync("Blind", new DeviceCommand(DeviceType.Cover,
        [
            DeviceCommandValue.Number("cover.position", 80),
            DeviceCommandValue.Number("cover.tiltPercent", 75),
        ]));

        (await Simulator.ValueAsync("Blind", "cover", "TargetPosition")).GetInt32().Should().Be(80);
        (await Simulator.ValueAsync("Blind", "cover", "TargetHorizontalTiltAngle")).GetInt32().Should().Be(45);
        var state = await host.WaitForAsync<CoverDevice>("Blind", cover => cover.Position == 80 && cover.TiltPercent == 75);
        state.State.Should().Be(CoverStateTokens.Open);

        await host.SendAsync("Blind", DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Enum("cover.state", CoverStateTokens.Stop)));
        (await Simulator.ValueAsync("Blind", "cover", "HoldPosition")).GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task A_garage_door_opens()
    {
        var host = fixture.Ready();

        await host.SendAsync("Garage", DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Enum("cover.state", CoverStateTokens.Open)));

        (await Simulator.ValueAsync("Garage", "door", "TargetDoorState")).GetInt32().Should().Be(0);
        var state = await host.WaitForAsync<CoverDevice>("Garage", cover => cover.State == CoverStateTokens.Open);
        state.DeviceClass.Should().Be(CoverDeviceClassTokens.Garage);
        state.Position.Should().BeNull();
    }

    [Fact]
    public async Task A_fan_takes_speed_swing_and_direction()
    {
        var host = fixture.Ready();

        await host.SendAsync("Ceiling Fan", new DeviceCommand(DeviceType.Fan,
        [
            DeviceCommandValue.Number("fan.percent", 75),
            DeviceCommandValue.Toggle("fan.oscillating", true),
            DeviceCommandValue.Enum("fan.direction", FanDirectionTokens.Reverse),
        ]));

        (await Simulator.ValueAsync("Ceiling Fan", "fan", "RotationSpeed")).GetDouble().Should().Be(75);
        (await Simulator.ValueAsync("Ceiling Fan", "fan", "SwingMode")).GetInt32().Should().Be(1);
        (await Simulator.ValueAsync("Ceiling Fan", "fan", "RotationDirection")).GetInt32().Should().Be(1);
        await host.WaitForAsync<FanDevice>("Ceiling Fan",
            fan => fan.Percent == 75 && fan.Oscillating == true && fan.Direction == FanDirectionTokens.Reverse);

        await host.SendAsync("Desk Fan", DeviceCommand.Single(DeviceType.Fan, DeviceCommandValue.Toggle("fan.isOn", true)));
        (await Simulator.ValueAsync("Desk Fan", "fan", "On")).GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task A_valve_opens_and_an_alarm_arms()
    {
        var host = fixture.Ready();

        await host.SendAsync("Sprinkler", DeviceCommand.Single(DeviceType.Valve, DeviceCommandValue.Toggle("valve.isOpen", true)));
        (await Simulator.ValueAsync("Sprinkler", "valve", "Active")).GetInt32().Should().Be(1);
        await host.WaitForAsync<ValveDevice>("Sprinkler", valve => valve.IsOpen && valve.State == ValveStateTokens.Stopped);

        await host.SendAsync("Alarm", DeviceCommand.Single(DeviceType.AlarmControlPanel,
            DeviceCommandValue.Enum("alarmcontrolpanel.state", AlarmControlPanelStateTokens.ArmedAway)));
        (await Simulator.ValueAsync("Alarm", "alarm", "SecuritySystemTargetState")).GetInt32().Should().Be(1);
        await host.WaitForAsync<AlarmControlPanelDevice>("Alarm", alarm => alarm.State == AlarmControlPanelStateTokens.ArmedAway);
    }

    [Fact]
    public async Task A_change_made_on_the_accessory_arrives_as_a_pushed_event()
    {
        var host = fixture.Ready();

        await Simulator.SetAsync("Hall Motion", "motion", "MotionDetected", true);
        await host.WaitForAsync<SensorDevice>("Hall Motion", sensor => sensor.MotionDetected == true);

        await Simulator.SetAsync("Leak Sensor", "leak", "LeakDetected", 1);
        await host.WaitForAsync<SensorDevice>("Leak Sensor", sensor => sensor.LeakDetected == true);

        await Simulator.SetAsync("Smoke Alarm", "smoke", "SmokeDetected", 1);
        await host.WaitForAsync<SmokeCoDetectorDevice>("Smoke Alarm", detector => detector.SmokeDetected == true);

        await Simulator.SetAsync("Thermostat", "thermostat", "CurrentTemperature", 20.5);
        await host.WaitForAsync<ClimateDevice>("Thermostat", climate => climate.CurrentTemperature == 20.5);
    }

    [Fact]
    public async Task A_capability_the_device_does_not_have_is_refused_and_nothing_is_written()
    {
        var host = fixture.Ready();

        var act = () => host.SendAsync("Plain Lamp", new DeviceCommand(DeviceType.Light,
        [
            DeviceCommandValue.Toggle("light.isOn", true),
            DeviceCommandValue.Number("light.brightness", 30),
        ]));

        await act.Should().ThrowAsync<NotSupportedException>();
        (await Simulator.ValueAsync("Plain Lamp", "light", "On")).GetBoolean().Should().BeFalse();
    }
}
