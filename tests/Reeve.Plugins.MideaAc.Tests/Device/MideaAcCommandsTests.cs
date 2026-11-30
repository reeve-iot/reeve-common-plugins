using AwesomeAssertions;
using Reeve.Plugins.MideaAc.Device;
using Reeve.Plugins.MideaAc.Protocol;

namespace Reeve.Plugins.MideaAc.Tests.Device;

public class MideaAcCommandsTests
{
    [Fact]
    public void The_state_query_body_is_the_one_the_device_answered()
    {
        Convert.ToHexString(MideaAcCommands.QueryStateBody)
            .Should().BeEquivalentTo("8100FF03FF000200000000000000000000000003");
    }

    [Fact]
    public void The_capabilities_query_body_is_the_one_the_device_answered()
    {
        Convert.ToHexString(MideaAcCommands.QueryCapabilitiesBody).Should().BeEquivalentTo("0100");
    }

    [Fact]
    public void The_captured_write_is_reproduced_byte_for_byte_from_the_preceding_reading()
    {
        MideaAcState.TryParse(Convert.FromHexString("c00146507f7f003000000065670000000000000000008b"), out var before, out _)
            .Should().BeTrue();

        var setpoint = MideaAcSetpoint.FromState(before!) with { TargetTemperature = 23.0 };

        var body = MideaAcCommands.BuildSetStateBody(setpoint);
        var frame = MideaFrame.Build(MideaFrameType.Control, MideaAcCommands.SetState, body, messageId: 0x02);

        Convert.ToHexString(frame).Should()
            .BeEquivalentTo("AA24AC00000000000002400347507F7F003000000000000000000000000000000000029094");
    }

    [Fact]
    public void A_setpoint_built_from_a_reading_preserves_every_field_the_caller_did_not_change()
    {
        MideaAcState.TryParse(Convert.FromHexString("c00146507f7f003000000065670000000000000000008b"), out var state, out _)
            .Should().BeTrue();

        var setpoint = MideaAcSetpoint.FromState(state!);

        setpoint.PowerOn.Should().BeTrue();
        setpoint.Mode.Should().Be(MideaOperationMode.Cool);
        setpoint.TargetTemperature.Should().Be(22.0);
        setpoint.FanSpeed.Should().Be(80);
        setpoint.SwingMode.Should().Be(0);
        setpoint.Fahrenheit.Should().BeFalse();
    }

    [Fact]
    public void The_beep_is_off_by_default_because_automation_should_not_chirp_at_night()
    {
        var body = MideaAcCommands.BuildSetStateBody(Basic());

        (body[0] & 0x40).Should().Be(0);
        (body[0] & 0x02).Should().Be(0x02, "the app control-source bit is always set");
    }

    [Fact]
    public void Powering_off_clears_only_the_power_bit_and_leaves_the_rest_of_the_state_intact()
    {
        var on = MideaAcCommands.BuildSetStateBody(Basic() with { PowerOn = true });
        var off = MideaAcCommands.BuildSetStateBody(Basic() with { PowerOn = false });

        (on[0] & 0x01).Should().Be(0x01);
        (off[0] & 0x01).Should().Be(0);
        off.AsSpan(1).ToArray().Should().Equal(on.AsSpan(1).ToArray());
    }

    [Theory]
    [InlineData(17.0, 0x01, 0)]
    [InlineData(22.0, 0x06, 0)]
    [InlineData(22.5, 0x16, 0)]
    [InlineData(30.0, 0x0E, 0)]
    public void Setpoints_inside_the_primary_range_use_the_four_bit_field(double target, int primary, int alternate)
    {
        var body = MideaAcCommands.BuildSetStateBody(Basic() with { TargetTemperature = target });

        (body[1] & 0x1F).Should().Be(primary);
        body[17].Should().Be((byte)alternate);
    }

    [Theory]
    [InlineData(16.0, 4)]
    [InlineData(14.0, 2)]
    public void Setpoints_outside_the_primary_range_move_to_the_alternate_field_and_zero_the_primary(double target, int alternate)
    {
        var body = MideaAcCommands.BuildSetStateBody(Basic() with { TargetTemperature = target });

        (body[1] & 0x0F).Should().Be(0);
        body[17].Should().Be((byte)alternate);
    }

    [Fact]
    public void The_mode_shares_a_byte_with_the_temperature_without_disturbing_it()
    {
        var body = MideaAcCommands.BuildSetStateBody(Basic() with
        {
            Mode = MideaOperationMode.Heat,
            TargetTemperature = 22.0,
        });

        ((body[1] >> 5) & 0x07).Should().Be((int)MideaOperationMode.Heat);
        (body[1] & 0x1F).Should().Be(0x06);
    }

    [Fact]
    public void The_swing_byte_keeps_its_fixed_high_bits()
    {
        var body = MideaAcCommands.BuildSetStateBody(Basic() with { SwingMode = (byte)MideaSwingMode.Both });

        body[6].Should().Be(0x3F);
    }

    [Fact]
    public void Eco_turbo_sleep_and_freeze_protection_land_in_their_documented_bits()
    {
        var body = MideaAcCommands.BuildSetStateBody(Basic() with
        {
            Eco = true,
            Turbo = true,
            Sleep = true,
            FreezeProtection = true,
        });

        (body[7] & 0x20).Should().Be(0x20, "alternate turbo bit");
        (body[8] & 0x80).Should().Be(0x80, "eco");
        (body[9] & 0x01).Should().Be(0x01, "sleep");
        (body[9] & 0x02).Should().Be(0x02, "turbo");
        (body[20] & 0x80).Should().Be(0x80, "freeze protection");
    }

    [Fact]
    public void The_humidity_byte_stays_zero_rather_than_carrying_an_invented_default()
    {
        MideaAcCommands.BuildSetStateBody(Basic())[18].Should().Be(0);
    }

    [Fact]
    public void The_fahrenheit_flag_is_echoed_rather_than_decided()
    {
        (MideaAcCommands.BuildSetStateBody(Basic() with { Fahrenheit = true })[9] & 0x04).Should().Be(0x04);
        (MideaAcCommands.BuildSetStateBody(Basic() with { Fahrenheit = false })[9] & 0x04).Should().Be(0);
    }

    [Fact]
    public void A_setpoint_built_from_an_unrecognised_mode_falls_back_to_something_that_neither_heats_nor_cools()
    {
        var payload = Convert.FromHexString("c00146507f7f003000000065670000000000000000008b");
        payload[2] = (byte)((payload[2] & 0x1F) | (0x07 << 5));
        MideaAcState.TryParse(payload, out var state, out _).Should().BeTrue();

        MideaAcSetpoint.FromState(state!).Mode.Should().Be(MideaOperationMode.FanOnly);
    }

    private static MideaAcSetpoint Basic() => new()
    {
        PowerOn = true,
        Mode = MideaOperationMode.Cool,
        TargetTemperature = 22.0,
        FanSpeed = (byte)MideaFanSpeed.High,
        SwingMode = 0,
    };
}
