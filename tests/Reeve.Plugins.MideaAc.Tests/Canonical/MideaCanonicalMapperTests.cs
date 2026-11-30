using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.MideaAc.Canonical;
using Reeve.Plugins.MideaAc.Device;

namespace Reeve.Plugins.MideaAc.Tests.Canonical;

public class MideaCanonicalMapperTests
{
    private const string RealCapabilitiesHex = "b5071202010113020101140201011502010116020101170201001a020101";

    private const string RealStateHex = "c00146507f7f003000000065670000000000000000008b";


    [Fact]
    public void The_descriptor_declares_the_seven_capabilities_the_real_unit_supports()
    {
        var descriptor = Describe(RealCapabilitiesHex);

        descriptor.CurrentTemperature.Should().NotBeNull();
        descriptor.TargetTemperature.Should().NotBeNull();
        descriptor.Mode.Should().NotBeNull();
        descriptor.FanMode.Should().NotBeNull();
        descriptor.SwingMode.Should().NotBeNull();
        descriptor.SwingHorizontalMode.Should().NotBeNull();
        descriptor.Preset.Should().NotBeNull();
    }

    [Fact]
    public void The_descriptor_declares_none_of_the_features_the_unit_does_not_have()
    {
        var descriptor = Describe(RealCapabilitiesHex);

        descriptor.CurrentHumidity.Should().BeNull("the unit has no humidity sensor");
        descriptor.TargetHumidity.Should().BeNull();
        descriptor.HeatingSetpoint.Should().BeNull("there is one setpoint, not a dual pair");
        descriptor.CoolingSetpoint.Should().BeNull();
        descriptor.BatteryLow.Should().BeNull("it is mains powered");
        descriptor.BatteryLevel.Should().BeNull();
        descriptor.ChildLock.Should().BeNull();
        descriptor.AwayMode.Should().BeNull();
        descriptor.AutoLock.Should().BeNull();
        descriptor.WindowDetection.Should().BeNull();
        descriptor.RunningState.Should().BeNull("the protocol does not report whether the compressor is running");
        descriptor.Position.Should().BeNull();
        descriptor.WorkdaysSchedule.Should().BeNull();
        descriptor.HolidaysSchedule.Should().BeNull();
        descriptor.EcoTemperature.Should().BeNull();
        descriptor.ComfortTemperature.Should().BeNull();
        descriptor.AwayPresetTemperature.Should().BeNull();
        descriptor.BoostTime.Should().BeNull();
        descriptor.AwayPresetDays.Should().BeNull();
        descriptor.Week.Should().BeNull();
        descriptor.LocalTemperatureCalibration.Should().BeNull();
    }

    [Fact]
    public void A_capabilities_reply_without_eco_yields_a_descriptor_without_a_preset()
    {
        var descriptor = Describe("b5071202010013020101140201011502010116020101170201001a020101");

        descriptor.Preset.Should().BeNull();
        descriptor.Mode.Should().NotBeNull("the rest of the descriptor is unaffected");
    }

    [Fact]
    public void A_unit_without_horizontal_swing_declares_only_the_vertical_capability()
    {
        var descriptor = Describe("b501" + "15020100");

        descriptor.SwingMode.Should().NotBeNull();
        descriptor.SwingHorizontalMode.Should().BeNull();
    }

    [Fact]
    public void The_mode_tokens_are_canonical_and_always_include_the_off_value()
    {
        var modes = Describe(RealCapabilitiesHex).Mode!.AllowedValues;

        modes.Should().BeEquivalentTo(new[]
        {
            ClimateModeTokens.SystemOff,
            ClimateModeTokens.Heat,
            ClimateModeTokens.Cool,
            ClimateModeTokens.Dry,
            ClimateModeTokens.Auto,
            ClimateModeTokens.FanOnly,
        });
    }

    [Fact]
    public void Turbo_is_declared_as_a_fan_token_so_it_stays_controllable_after_losing_the_preset_slot()
    {
        Describe(RealCapabilitiesHex).FanMode!.AllowedValues.Should().BeEquivalentTo(new[]
        {
            ClimateFanModeTokens.Low,
            ClimateFanModeTokens.Medium,
            ClimateFanModeTokens.High,
            ClimateFanModeTokens.Auto,
            ClimateFanModeTokens.Turbo,
        });
    }

    [Fact]
    public void A_unit_without_turbo_does_not_declare_the_turbo_fan_token()
    {
        Describe("b501" + "1a020102").FanMode!.AllowedValues.Should().NotContain(ClimateFanModeTokens.Turbo);
        Describe("b501" + "1a020100").FanMode!.AllowedValues.Should().Contain(ClimateFanModeTokens.Turbo);
    }


    [Fact]
    public void The_target_temperature_capability_carries_min_16_max_30_and_a_half_degree_step()
    {
        var target = Describe(RealCapabilitiesHex).TargetTemperature!;

        target.MinValue.Should().Be(16);
        target.MaxValue.Should().Be(30);
        target.Step.Should().Be(0.5);
        target.IsControllable.Should().BeTrue();
    }

    [Fact]
    public void The_target_temperature_capability_does_not_carry_a_unit_of_its_own()
    {
        Describe(RealCapabilitiesHex).TargetTemperature!.Unit.Should().BeNull();
    }

    [Fact]
    public void The_current_temperature_capability_is_read_only()
    {
        Describe(RealCapabilitiesHex).CurrentTemperature!.IsControllable.Should().BeFalse();
    }

    [Fact]
    public void The_unmapped_properties_are_declared_read_only_because_the_raw_write_path_cannot_reach_them()
    {
        var unmapped = Describe(RealCapabilitiesHex).UnmappedProperties!;

        unmapped.Select(p => p.Key).Should().BeEquivalentTo(new[]
        {
            MideaCanonicalKeys.Vendor.OutdoorTemperature,
            MideaCanonicalKeys.Vendor.ErrorCode,
            MideaCanonicalKeys.Vendor.DisplayOn,
            MideaCanonicalKeys.Vendor.FreezeProtection,
            MideaCanonicalKeys.Vendor.Turbo,
        });

        unmapped.Should().NotBeEmpty().And.OnlyContain(p => !p.IsControllable);
    }

    [Fact]
    public void A_unit_without_freeze_protection_does_not_surface_it_even_as_a_raw_property()
    {
        Describe("b501" + "13020100").UnmappedProperties!
            .Select(p => p.Key).Should().NotContain(MideaCanonicalKeys.Vendor.FreezeProtection);
    }

    [Fact]
    public void The_real_reading_maps_to_the_expected_canonical_state()
    {
        var device = (ClimateDevice)BuildState(RealStateHex, RealCapabilitiesHex);

        device.Mode.Should().Be(ClimateModeTokens.Cool);
        device.TargetTemperature.Should().Be(22.0);
        device.CurrentTemperature.Should().Be(25.5);
        device.FanMode.Should().Be(ClimateFanModeTokens.High);
        device.SwingMode.Should().Be(ClimateSwingModeTokens.Off);
        device.SwingHorizontalMode.Should().Be(ClimateSwingModeTokens.Off);
        device.Preset.Should().Be(ClimatePresetTokens.Manual);
    }

    [Fact]
    public void A_powered_off_unit_reports_system_off_rather_than_the_mode_it_would_resume_in()
    {
        var payload = Convert.FromHexString(RealStateHex);
        payload[1] &= 0xFE;

        var device = (ClimateDevice)BuildState(Convert.ToHexString(payload), RealCapabilitiesHex);

        device.Mode.Should().Be(ClimateModeTokens.SystemOff);
    }

    [Fact]
    public void The_outdoor_temperature_travels_as_a_raw_property_because_the_canonical_model_has_no_slot()
    {
        var device = (ClimateDevice)BuildState(RealStateHex, RealCapabilitiesHex);

        var outdoor = device.UnmappedProperties!.Single(p => p.Key == MideaCanonicalKeys.Vendor.OutdoorTemperature);
        outdoor.CurrentValue.Should().Be("26.5");
        outdoor.Writable.Should().BeFalse();
    }

    [Fact]
    public void A_missing_outdoor_reading_stays_absent_rather_than_becoming_zero()
    {
        var payload = Convert.FromHexString(RealStateHex);
        payload[12] = 0xFF;

        var device = (ClimateDevice)BuildState(Convert.ToHexString(payload), RealCapabilitiesHex);

        device.UnmappedProperties!.Single(p => p.Key == MideaCanonicalKeys.Vendor.OutdoorTemperature)
            .CurrentValue.Should().BeNull();
    }

    [Fact]
    public void Turbo_is_reported_through_the_fan_mode_it_occupies()
    {
        var payload = Convert.FromHexString(RealStateHex);
        payload[8] |= 0x20;

        var device = (ClimateDevice)BuildState(Convert.ToHexString(payload), RealCapabilitiesHex);

        device.FanMode.Should().Be(ClimateFanModeTokens.Turbo);
    }

    [Fact]
    public void Vertical_and_horizontal_swing_are_read_from_their_own_bits()
    {
        var payload = Convert.FromHexString(RealStateHex);
        payload[7] = 0x3C;

        var device = (ClimateDevice)BuildState(Convert.ToHexString(payload), RealCapabilitiesHex);

        device.SwingMode.Should().Be(ClimateSwingModeTokens.On);
        device.SwingHorizontalMode.Should().Be(ClimateSwingModeTokens.Off);
    }

    [Fact]
    public void A_state_reported_by_a_unit_without_eco_carries_no_preset_at_all()
    {
        var device = (ClimateDevice)BuildState(RealStateHex, "b5071202010013020101140201011502010116020101170201001a020101");

        device.Preset.Should().BeNull();
    }


    [Fact]
    public void Setting_the_mode_to_system_off_clears_power_and_setting_any_other_mode_sets_it()
    {
        var current = Current();

        var off = Apply(current, DeviceCommandValue.Enum(MideaCanonicalKeys.Mode, ClimateModeTokens.SystemOff));
        off.PowerOn.Should().BeFalse();

        var heat = Apply(current with { PowerOn = false }, DeviceCommandValue.Enum(MideaCanonicalKeys.Mode, ClimateModeTokens.Heat));
        heat.PowerOn.Should().BeTrue();
        heat.Mode.Should().Be(MideaOperationMode.Heat);
    }

    [Fact]
    public void Turning_on_into_a_mode_produces_a_single_frame_carrying_both()
    {
        var setpoint = Apply(Current() with { PowerOn = false }, DeviceCommandValue.Enum(MideaCanonicalKeys.Mode, ClimateModeTokens.Cool));

        var body = MideaAcCommands.BuildSetStateBody(setpoint);

        (body[0] & 0x01).Should().Be(0x01, "power on");
        ((body[1] >> 5) & 0x07).Should().Be((int)MideaOperationMode.Cool, "and the mode, in the same body");
    }

    [Fact]
    public void Switching_off_leaves_every_other_field_untouched()
    {
        var current = Current();

        var off = Apply(current, DeviceCommandValue.Enum(MideaCanonicalKeys.Mode, ClimateModeTokens.SystemOff));

        off.Should().Be(current with { PowerOn = false });
    }

    [Fact]
    public void The_target_temperature_command_changes_only_the_setpoint()
    {
        var current = Current();

        var applied = Apply(current, DeviceCommandValue.Number(MideaCanonicalKeys.TargetTemperature, 23.5));

        applied.Should().Be(current with { TargetTemperature = 23.5 });
    }

    [Fact]
    public void Selecting_a_named_fan_speed_cancels_turbo()
    {
        var applied = Apply(Current() with { Turbo = true }, DeviceCommandValue.Enum(MideaCanonicalKeys.FanMode, ClimateFanModeTokens.Low));

        applied.Turbo.Should().BeFalse();
        applied.FanSpeed.Should().Be((byte)MideaFanSpeed.Low);
    }

    [Fact]
    public void Selecting_turbo_sets_the_flag_and_leaves_the_underlying_speed_alone()
    {
        var current = Current();

        var applied = Apply(current, DeviceCommandValue.Enum(MideaCanonicalKeys.FanMode, ClimateFanModeTokens.Turbo));

        applied.Turbo.Should().BeTrue();
        applied.FanSpeed.Should().Be(current.FanSpeed);
    }

    [Fact]
    public void The_two_swing_capabilities_write_to_their_own_bits_without_disturbing_each_other()
    {
        var vertical = Apply(Current(), DeviceCommandValue.Enum(MideaCanonicalKeys.SwingMode, ClimateSwingModeTokens.On));
        vertical.SwingMode.Should().Be(0x0C);

        var both = Apply(vertical, DeviceCommandValue.Enum(MideaCanonicalKeys.SwingHorizontalMode, ClimateSwingModeTokens.On));
        both.SwingMode.Should().Be((byte)MideaSwingMode.Both);

        var horizontalOnly = Apply(both, DeviceCommandValue.Enum(MideaCanonicalKeys.SwingMode, ClimateSwingModeTokens.Off));
        horizontalOnly.SwingMode.Should().Be((byte)MideaSwingMode.Horizontal);
    }

    [Fact]
    public void The_preset_maps_onto_the_eco_flag_in_both_directions()
    {
        Apply(Current(), DeviceCommandValue.Enum(MideaCanonicalKeys.Preset, ClimatePresetTokens.Eco)).Eco.Should().BeTrue();
        Apply(Current() with { Eco = true }, DeviceCommandValue.Enum(MideaCanonicalKeys.Preset, ClimatePresetTokens.Manual)).Eco.Should().BeFalse();
    }

    [Fact]
    public void A_multi_capability_command_is_folded_into_one_setpoint()
    {
        var command = new DeviceCommand(DeviceType.Climate,
        [
            DeviceCommandValue.Enum(MideaCanonicalKeys.Mode, ClimateModeTokens.Heat),
            DeviceCommandValue.Number(MideaCanonicalKeys.TargetTemperature, 24.0),
            DeviceCommandValue.Enum(MideaCanonicalKeys.FanMode, ClimateFanModeTokens.Auto),
        ]);

        var (setpoint, unhandled) = MideaCanonicalMapper.ApplyCommand(Current(), command, Capabilities(RealCapabilitiesHex));

        setpoint.Mode.Should().Be(MideaOperationMode.Heat);
        setpoint.TargetTemperature.Should().Be(24.0);
        setpoint.FanSpeed.Should().Be((byte)MideaFanSpeed.Auto);
        unhandled.Should().BeEmpty();
    }

    [Fact]
    public void A_capability_this_driver_does_not_handle_is_reported_rather_than_ignored()
    {
        var command = DeviceCommand.Single(DeviceType.Climate,
            DeviceCommandValue.Number("climate.targetHumidity", 55));

        var (setpoint, unhandled) = MideaCanonicalMapper.ApplyCommand(Current(), command, Capabilities(RealCapabilitiesHex));

        setpoint.Should().Be(Current());
        unhandled.Should().ContainSingle().Which.Should().Be("climate.targetHumidity");
    }

    private static MideaAcCapabilities Capabilities(string hex)
    {
        MideaAcCapabilities.TryParse(Convert.FromHexString(hex), out var capabilities, out var error).Should().BeTrue(error);
        return capabilities!;
    }

    [Fact]
    public void A_target_above_the_room_starts_a_switched_off_unit_heating()
    {
        var off = Current() with { PowerOn = false, Mode = MideaOperationMode.Cool, TargetTemperature = 24 };

        var result = Apply(off, DeviceCommandValue.Number(MideaCanonicalKeys.TargetTemperature, 24), room: 20);

        result.PowerOn.Should().BeTrue();
        result.Mode.Should().Be(MideaOperationMode.Heat, "24 °C in a 20 °C room means heat");
    }

    [Fact]
    public void A_target_below_the_room_starts_a_switched_off_unit_cooling()
    {
        var off = Current() with { PowerOn = false, Mode = MideaOperationMode.Heat, TargetTemperature = 20 };

        var result = Apply(off, DeviceCommandValue.Number(MideaCanonicalKeys.TargetTemperature, 20), room: 26);

        result.PowerOn.Should().BeTrue();
        result.Mode.Should().Be(MideaOperationMode.Cool);
    }

    [Fact]
    public void Changing_the_fan_on_a_switched_off_unit_also_starts_it()
    {
        var off = Current() with { PowerOn = false, TargetTemperature = 25 };

        var result = Apply(off, DeviceCommandValue.Enum(MideaCanonicalKeys.FanMode, ClimateFanModeTokens.High), room: 21);

        result.PowerOn.Should().BeTrue();
        result.FanSpeed.Should().Be((byte)MideaFanSpeed.High);
    }

    [Fact]
    public void A_target_that_matches_the_room_keeps_the_remembered_mode()
    {
        var off = Current() with { PowerOn = false, Mode = MideaOperationMode.Dry, TargetTemperature = 22 };

        var result = Apply(off, DeviceCommandValue.Number(MideaCanonicalKeys.TargetTemperature, 22), room: 22.2);

        result.PowerOn.Should().BeTrue();
        result.Mode.Should().Be(MideaOperationMode.Dry);
    }

    [Fact]
    public void With_no_room_reading_the_remembered_mode_is_kept()
    {
        var off = Current() with { PowerOn = false, Mode = MideaOperationMode.Auto, TargetTemperature = 23 };

        var result = Apply(off, DeviceCommandValue.Number(MideaCanonicalKeys.TargetTemperature, 23), room: null);

        result.PowerOn.Should().BeTrue();
        result.Mode.Should().Be(MideaOperationMode.Auto);
    }

    [Fact]
    public void A_unit_that_cannot_heat_is_never_started_heating()
    {
        var noHeat = RealCapabilitiesHex.Replace("14020101", "14020100", StringComparison.Ordinal);
        Capabilities(noHeat).SupportedModes.Should().NotContain(MideaOperationMode.Heat, "otherwise this proves nothing");

        var off = Current() with { PowerOn = false, Mode = MideaOperationMode.Cool, TargetTemperature = 26 };

        var result = Apply(off, DeviceCommandValue.Number(MideaCanonicalKeys.TargetTemperature, 26), room: 19, capabilitiesHex: noHeat);

        result.PowerOn.Should().BeTrue();
        result.Mode.Should().Be(MideaOperationMode.Cool, "the remembered mode stands when the inferred one is unsupported");
    }

    [Fact]
    public void Switching_off_and_setting_a_target_in_one_command_leaves_the_unit_off()
    {
        var on = Current() with { PowerOn = true };

        var command = new DeviceCommand(DeviceType.Climate,
        [
            DeviceCommandValue.Enum(MideaCanonicalKeys.Mode, ClimateModeTokens.SystemOff),
            DeviceCommandValue.Number(MideaCanonicalKeys.TargetTemperature, 28.0),
        ]);

        var (setpoint, _) = MideaCanonicalMapper.ApplyCommand(on, command, Capabilities(RealCapabilitiesHex), indoorTemperature: 19);

        setpoint.PowerOn.Should().BeFalse("an explicit mode is an instruction, not a hint");
        setpoint.TargetTemperature.Should().Be(28.0, "the stored target still changes");
    }

    [Fact]
    public void Swing_and_preset_do_not_start_a_switched_off_unit()
    {
        var off = Current() with { PowerOn = false };

        Apply(off, DeviceCommandValue.Enum(MideaCanonicalKeys.SwingMode, ClimateSwingModeTokens.On), room: 19)
            .PowerOn.Should().BeFalse();
        Apply(off, DeviceCommandValue.Enum(MideaCanonicalKeys.Preset, ClimatePresetTokens.Eco), room: 19)
            .PowerOn.Should().BeFalse();
    }

    [Fact]
    public void A_running_unit_is_left_in_the_mode_it_is_already_in()
    {
        var running = Current() with { PowerOn = true, Mode = MideaOperationMode.Dry, TargetTemperature = 20 };

        var result = Apply(running, DeviceCommandValue.Number(MideaCanonicalKeys.TargetTemperature, 20), room: 27);

        result.Mode.Should().Be(MideaOperationMode.Dry, "the inference is only for a unit that is off");
    }

    private static MideaAcState State(string hex)
    {
        MideaAcState.TryParse(Convert.FromHexString(hex), out var state, out var error).Should().BeTrue(error);
        return state!;
    }

    private static Reeve.PluginAbstractions.DiscoveredClimateDevice Describe(string capabilitiesHex) =>
        MideaCanonicalMapper.BuildDescriptor("midea:1", "AC - test", Capabilities(capabilitiesHex));

    private static CanonicalDevice BuildState(string stateHex, string capabilitiesHex) =>
        MideaCanonicalMapper.BuildState(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            "midea:1",
            "AC - test",
            State(stateHex),
            Capabilities(capabilitiesHex),
            online: true,
            DateTimeOffset.UnixEpoch);

    private static MideaAcSetpoint Current() => MideaAcSetpoint.FromState(State(RealStateHex));

    private static MideaAcSetpoint Apply(MideaAcSetpoint current, DeviceCommandValue value) =>
        MideaCanonicalMapper.ApplyCommand(current, DeviceCommand.Single(DeviceType.Climate, value), Capabilities(RealCapabilitiesHex)).Setpoint;

    private static MideaAcSetpoint Apply(
        MideaAcSetpoint current, DeviceCommandValue value, double? room, string capabilitiesHex = RealCapabilitiesHex) =>
        MideaCanonicalMapper.ApplyCommand(
            current, DeviceCommand.Single(DeviceType.Climate, value), Capabilities(capabilitiesHex), room).Setpoint;
}
