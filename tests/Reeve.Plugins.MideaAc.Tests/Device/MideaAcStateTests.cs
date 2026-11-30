using AwesomeAssertions;
using Reeve.Plugins.MideaAc.Device;

namespace Reeve.Plugins.MideaAc.Tests.Device;

public class MideaAcStateTests
{
    [Fact]
    public void Every_captured_state_payload_decodes_to_the_values_recorded_alongside_it()
    {
        GoldenVectors.StatePayloads.Should().NotBeEmpty();

        foreach (var vector in GoldenVectors.StatePayloads)
        {
            MideaAcState.TryParse(vector.Bytes, out var state, out var error).Should().BeTrue(error);
            var decoded = vector.Decoded!;

            state!.PowerOn.Should().Be(decoded["power"].GetBoolean());
            state.RawOperationMode.Should().Be(decoded["mode"].GetByte());
            state.TargetTemperature.Should().Be(decoded["target_temperature"].GetDouble());
            state.RawFanSpeed.Should().Be(decoded["fan_speed"].GetByte());
            state.IndoorTemperature.Should().Be(decoded["indoor_temperature"].GetDouble());
            state.OutdoorTemperature.Should().Be(decoded["outdoor_temperature"].GetDouble());
        }
    }

    [Fact]
    public void The_reading_after_the_write_shows_the_new_setpoint()
    {
        var before = Parse("c00146507f7f003000000065670000000000000000008b");
        var after = Parse("c00147507f7f0030000000656700000000000000000000");

        before.TargetTemperature.Should().Be(22.0);
        after.TargetTemperature.Should().Be(23.0);
        after.OperationMode.Should().Be(MideaOperationMode.Cool, "the write must not have disturbed the mode");
        after.RawFanSpeed.Should().Be(before.RawFanSpeed, "nor the fan");
    }

    [Fact]
    public void Named_values_are_resolved_for_the_real_reading()
    {
        var state = Parse("c00146507f7f003000000065670000000000000000008b");

        state.OperationMode.Should().Be(MideaOperationMode.Cool);
        state.FanSpeed.Should().Be(MideaFanSpeed.High);
        state.SwingMode.Should().Be(MideaSwingMode.Off);
        state.PowerOn.Should().BeTrue();
        state.ErrorCode.Should().Be(0);
    }


    [Fact]
    public void An_unknown_mode_is_preserved_as_a_raw_value_and_not_forced_into_a_named_one()
    {
        var payload = Convert.FromHexString("c00146507f7f003000000065670000000000000000008b");
        payload[2] = (byte)((payload[2] & 0x1F) | (0x07 << 5));

        MideaAcState.TryParse(payload, out var state, out _).Should().BeTrue();

        state!.OperationMode.Should().BeNull("7 is not a mode this driver knows");
        state.RawOperationMode.Should().Be(7);
    }

    [Fact]
    public void An_intermediate_fan_speed_is_preserved_rather_than_rounded_to_a_named_step()
    {
        var payload = Convert.FromHexString("c00146507f7f003000000065670000000000000000008b");
        payload[3] = 55;

        MideaAcState.TryParse(payload, out var state, out _).Should().BeTrue();

        state!.FanSpeed.Should().BeNull();
        state.RawFanSpeed.Should().Be(55);
    }

    [Fact]
    public void An_unknown_swing_value_is_preserved_as_raw()
    {
        var payload = Convert.FromHexString("c00146507f7f003000000065670000000000000000008b");
        payload[7] = 0x35;

        MideaAcState.TryParse(payload, out var state, out _).Should().BeTrue();

        state!.SwingMode.Should().BeNull();
        state.RawSwingMode.Should().Be(5);
    }

    [Fact]
    public void A_sensor_reporting_0xFF_yields_no_reading_rather_than_a_plausible_number()
    {
        var payload = Convert.FromHexString("c00146507f7f003000000065670000000000000000008b");
        payload[12] = 0xFF;

        MideaAcState.TryParse(payload, out var state, out _).Should().BeTrue();

        state!.OutdoorTemperature.Should().BeNull();
        state.IndoorTemperature.Should().Be(25.5, "the other sensor is unaffected");
    }

    [Fact]
    public void A_payload_too_short_to_carry_freeze_protection_reports_it_as_unknown_not_off()
    {
        var full = Convert.FromHexString("c00146507f7f003000000065670000000000000000008b");
        full.Should().HaveCountGreaterThan(21);

        Parse(Convert.ToHexString(full)).FreezeProtection.Should().NotBeNull();
        Parse(Convert.ToHexString(full.AsSpan(0, 18).ToArray())).FreezeProtection.Should().BeNull();
    }

    [Fact]
    public void Half_degree_setpoints_decode()
    {
        var payload = Convert.FromHexString("c00146507f7f003000000065670000000000000000008b");
        payload[2] |= 0x10;

        MideaAcState.TryParse(payload, out var state, out _).Should().BeTrue();
        state!.TargetTemperature.Should().Be(22.5);
    }

    [Fact]
    public void The_alternate_setpoint_field_wins_when_the_device_uses_it()
    {
        var payload = Convert.FromHexString("c00140507f7f003000000065670000000000000000008b");
        payload[13] = 4;
        payload[13] = 2;

        MideaAcState.TryParse(payload, out var state, out _).Should().BeTrue();
        state!.TargetTemperature.Should().Be(14.0);
    }

    [Fact]
    public void The_display_flag_is_read_from_its_inverted_sentinel()
    {
        var on = Convert.FromHexString("c00146507f7f003000000065670000000000000000008b");
        var off = (byte[])on.Clone();
        off[14] = 0x70;

        Parse(Convert.ToHexString(on)).DisplayOn.Should().BeTrue();
        Parse(Convert.ToHexString(off)).DisplayOn.Should().BeFalse();
    }

    [Fact]
    public void Turbo_is_recognised_from_either_of_the_two_bits_that_carry_it()
    {
        var viaByte8 = Convert.FromHexString("c00146507f7f003000000065670000000000000000008b");
        viaByte8[8] |= 0x20;

        var viaByte10 = Convert.FromHexString("c00146507f7f003000000065670000000000000000008b");
        viaByte10[10] |= 0x02;

        Parse(Convert.ToHexString(viaByte8)).Turbo.Should().BeTrue();
        Parse(Convert.ToHexString(viaByte10)).Turbo.Should().BeTrue();
        Parse("c00146507f7f003000000065670000000000000000008b").Turbo.Should().BeFalse();
    }

    [Fact]
    public void A_payload_that_is_not_a_state_reply_is_rejected()
    {
        MideaAcState.TryParse(Convert.FromHexString("b5071202010113020101140201011502010116020101170201001a020101"),
            out _, out var error).Should().BeFalse();

        error.Should().Contain("expected 0xC0");
    }

    [Fact]
    public void A_truncated_state_payload_is_rejected_rather_than_read_past_its_end()
    {
        MideaAcState.TryParse(Convert.FromHexString("c00146507f7f00"), out _, out var error).Should().BeFalse();
        error.Should().Contain("minimum");
    }

    private static MideaAcState Parse(string hex)
    {
        MideaAcState.TryParse(Convert.FromHexString(hex), out var state, out var error).Should().BeTrue(error);
        return state!;
    }
}
