using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Nut.Canonical;

namespace Reeve.Plugins.Nut.Tests.Canonical;

public class NutSensorMapperTests
{
    private static readonly Guid Id = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly DateTimeOffset Received = new(2026, 11, 6, 12, 0, 0, TimeSpan.Zero);

    private static Dictionary<string, string> Vars(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

    private static NutReading Map(Dictionary<string, string> vars, int? configuredNominal = null) =>
        NutSensorMapper.Map(Id, "nut:host/ups", "UPS", vars, configuredNominal, Received);

    private static string? Unmapped(NutReading reading, string key) =>
        reading.State.UnmappedProperties!.Single(p => p.Key == key).CurrentValue;

    [Fact]
    public void Measured_power_wins_over_estimate()
    {
        var reading = Map(Vars(("ups.realpower", "267"), ("ups.load", "26"), ("ups.realpower.nominal", "1000")));

        reading.State.Power.Should().Be(267);
        reading.PowerSource.Should().Be(NutPowerSource.Measured);
        Unmapped(reading, NutStateKeys.PowerEstimated).Should().Be("false");
    }

    [Fact]
    public void Measured_power_wins_over_a_configured_nominal()
    {
        var reading = Map(Vars(("ups.realpower", "267"), ("ups.load", "26")), configuredNominal: 800);

        reading.State.Power.Should().Be(267);
        reading.PowerSource.Should().Be(NutPowerSource.Measured);
        Unmapped(reading, NutStateKeys.PowerEstimated).Should().Be("false");
    }

    [Fact]
    public void Estimates_from_ups_nominal()
    {
        var reading = Map(Vars(("ups.load", "26"), ("ups.realpower.nominal", "1000")));

        reading.State.Power.Should().Be(260);
        reading.PowerSource.Should().Be(NutPowerSource.Estimated);
        Unmapped(reading, NutStateKeys.PowerEstimated).Should().Be("true");
    }

    [Fact]
    public void Configured_nominal_overrides_ups_nominal()
    {
        var reading = Map(Vars(("ups.load", "50"), ("ups.realpower.nominal", "1000")), configuredNominal: 800);

        reading.State.Power.Should().Be(400);
        reading.PowerSource.Should().Be(NutPowerSource.Estimated);
    }

    [Fact]
    public void Estimates_from_configured_nominal_when_ups_has_none()
    {
        var vars = Vars(("ups.load", "10"));

        Map(vars, configuredNominal: 600).State.Power.Should().Be(60);
        NutSensorMapper.SupportedKeys(vars, 600).Should().Contain(NutStateKeys.Power);
    }

    [Fact]
    public void No_power_source_leaves_power_absent()
    {
        var vars = Vars(("battery.charge", "100"));
        var reading = Map(vars);

        reading.State.Power.Should().BeNull();
        reading.PowerSource.Should().Be(NutPowerSource.None);
        NutSensorMapper.SupportedKeys(vars, null).Should().NotContain(NutStateKeys.Power);
    }

    [Fact]
    public void Zero_load_is_a_real_zero()
    {
        var reading = Map(Vars(("ups.load", "0"), ("ups.realpower.nominal", "1000")));

        reading.State.Power.Should().Be(0);
        reading.PowerSource.Should().Be(NutPowerSource.Estimated);
    }

    [Fact]
    public void Non_numeric_values_are_absent_not_zero()
    {
        var withEstimate = Map(Vars(("output.voltage", "n/a"), ("ups.realpower", ""), ("ups.load", "20"),
            ("ups.realpower.nominal", "500")));
        withEstimate.State.Voltage.Should().BeNull();
        withEstimate.State.Power.Should().Be(100);
        withEstimate.PowerSource.Should().Be(NutPowerSource.Estimated);

        var withoutEstimate = Map(Vars(("output.voltage", "n/a"), ("ups.realpower", "")));
        withoutEstimate.State.Voltage.Should().BeNull();
        withoutEstimate.State.Power.Should().BeNull();
        withoutEstimate.PowerSource.Should().Be(NutPowerSource.None);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public void Non_finite_values_are_absent(string raw)
    {
        var reading = Map(Vars(("ups.realpower", raw), ("output.voltage", raw), ("battery.charge", raw)));

        reading.State.Power.Should().BeNull();
        reading.State.Voltage.Should().BeNull();
        reading.State.BatteryLevel.Should().BeNull();
        reading.PowerSource.Should().Be(NutPowerSource.None);
    }

    [Fact]
    public void Status_tokens_map_flags()
    {
        var onBattery = Map(Vars(("ups.status", "OB LB")));
        onBattery.State.BatteryLow.Should().BeTrue();
        Unmapped(onBattery, NutStateKeys.OnBattery).Should().Be("true");
        Unmapped(onBattery, NutStateKeys.Status).Should().Be("OB LB");

        var online = Map(Vars(("ups.status", "OL CHRG")));
        online.State.BatteryLow.Should().BeFalse();
        Unmapped(online, NutStateKeys.OnBattery).Should().Be("false");
        Unmapped(online, NutStateKeys.Status).Should().Be("OL CHRG");
    }

    [Fact]
    public void Status_tokens_are_compared_whole_and_case_sensitively()
    {
        var reading = Map(Vars(("ups.status", "OL lb OBX")));

        reading.State.BatteryLow.Should().BeFalse();
        Unmapped(reading, NutStateKeys.OnBattery).Should().Be("false");
    }

    [Fact]
    public void Missing_status_leaves_flags_absent()
    {
        var vars = Vars(("battery.charge", "90"));
        var reading = Map(vars);

        reading.State.BatteryLow.Should().BeNull();
        (reading.State.UnmappedProperties ?? []).Select(p => p.Key).Should().NotContain(
            [NutStateKeys.Status, NutStateKeys.OnBattery]);
        NutSensorMapper.SupportedKeys(vars, null).Should().NotContain(
            [NutStateKeys.BatteryLow, NutStateKeys.OnBattery]);
    }

    [Fact]
    public void Typed_fields_map_their_sources()
    {
        var reading = Map(Vars(("output.voltage", "230.4"), ("output.current", "1.2"), ("battery.charge", "87"),
            ("input.voltage", "229.0")));

        reading.State.Voltage.Should().Be(230.4);
        reading.State.Current.Should().Be(1.2);
        reading.State.BatteryLevel.Should().Be(87);
        Unmapped(reading, NutStateKeys.InputVoltage).Should().Be("229");
    }

    [Fact]
    public void Input_voltage_never_feeds_the_typed_voltage()
    {
        var vars = Vars(("input.voltage", "229.0"));

        Map(vars).State.Voltage.Should().BeNull();
        NutSensorMapper.SupportedKeys(vars, null).Should().NotContain(NutStateKeys.Voltage);
    }

    [Fact]
    public void Current_is_never_derived()
    {
        var vars = Vars(("ups.realpower", "200"), ("output.voltage", "230"));
        var reading = Map(vars);

        reading.State.Current.Should().BeNull();
        NutSensorMapper.SupportedKeys(vars, null).Should().NotContain(NutStateKeys.Current);
    }

    [Fact]
    public void Plain_unmapped_numbers_carry_their_sources()
    {
        var reading = Map(Vars(("battery.runtime", "1800"), ("ups.power", "420"), ("ups.load", "26")));

        Unmapped(reading, NutStateKeys.BatteryRuntime).Should().Be("1800");
        Unmapped(reading, NutStateKeys.ApparentPower).Should().Be("420");
        Unmapped(reading, NutStateKeys.Load).Should().Be("26");
    }

    [Fact]
    public void Unmapped_numbers_that_do_not_parse_are_null()
    {
        var reading = Map(Vars(("battery.runtime", "soon")));

        Unmapped(reading, NutStateKeys.BatteryRuntime).Should().BeNull();
    }

    [Fact]
    public void State_is_online_and_stamped_with_the_receipt_time()
    {
        var reading = Map(Vars(("ups.realpower", "10")));

        reading.State.Id.Should().Be(Id);
        reading.State.SourceId.Should().Be("nut:host/ups");
        reading.State.FriendlyName.Should().Be("UPS");
        reading.State.Online.Should().BeTrue();
        reading.State.LastUpdateUtc.Should().Be(Received);
        reading.State.ReportedKeys.Should().BeNull();
    }

    [Fact]
    public void Unmapped_state_properties_are_read_only()
    {
        var reading = Map(Vars(("ups.status", "OL"), ("ups.realpower", "10")));

        reading.State.UnmappedProperties!.Should().NotBeEmpty().And.OnlyContain(p => !p.Writable);
    }

    [Fact]
    public void Describe_declares_only_supported_keys()
    {
        var vars = Vars(("ups.realpower", "100"), ("ups.status", "OL"));
        var descriptor = NutSensorMapper.Describe("nut:host/ups", "UPS", NutSensorMapper.SupportedKeys(vars, null));

        descriptor.Power.Should().NotBeNull();
        descriptor.BatteryLow.Should().NotBeNull();
        descriptor.Voltage.Should().BeNull();
        descriptor.Current.Should().BeNull();
        descriptor.BatteryLevel.Should().BeNull();
        descriptor.UnmappedProperties!.Select(p => p.Key).Should().BeEquivalentTo(
            [NutStateKeys.Status, NutStateKeys.OnBattery, NutStateKeys.PowerEstimated]);
    }

    [Fact]
    public void Describe_declares_every_feature_when_everything_is_reported()
    {
        var vars = Vars(("ups.realpower", "100"), ("ups.status", "OL"), ("output.voltage", "230"),
            ("output.current", "0.5"), ("battery.charge", "100"), ("battery.runtime", "900"),
            ("input.voltage", "230"), ("ups.power", "300"), ("ups.load", "20"));
        var descriptor = NutSensorMapper.Describe("nut:host/ups", "UPS", NutSensorMapper.SupportedKeys(vars, null));

        descriptor.Power!.StateKey.Should().Be(NutStateKeys.Power);
        descriptor.Voltage!.StateKey.Should().Be(NutStateKeys.Voltage);
        descriptor.Current!.StateKey.Should().Be(NutStateKeys.Current);
        descriptor.BatteryLevel!.StateKey.Should().Be(NutStateKeys.BatteryLevel);
        descriptor.BatteryLow!.StateKey.Should().Be(NutStateKeys.BatteryLow);
        new[] { descriptor.Power, descriptor.Voltage, descriptor.Current, descriptor.BatteryLevel }
            .Should().NotBeEmpty().And.OnlyContain(f => f!.Unit == null && !f.IsControllable);
        descriptor.UnmappedProperties!.Should().NotBeEmpty().And.OnlyContain(p => !p.IsControllable);
        descriptor.UnmappedProperties!.Select(p => p.Key).Should().BeEquivalentTo(
        [
            NutStateKeys.Status, NutStateKeys.OnBattery, NutStateKeys.BatteryRuntime, NutStateKeys.InputVoltage,
            NutStateKeys.ApparentPower, NutStateKeys.Load, NutStateKeys.PowerEstimated,
        ]);
    }

    [Fact]
    public void Describe_matches_the_state_it_will_be_paired_with()
    {
        var vars = Vars(("ups.load", "20"), ("ups.status", "OL"), ("battery.charge", "100"));
        var supported = NutSensorMapper.SupportedKeys(vars, 500);
        var descriptor = NutSensorMapper.Describe("nut:host/ups", "UPS", supported);
        var state = Map(vars, 500).State;

        descriptor.UnmappedProperties!.Select(p => p.Key).Should().BeEquivalentTo(
            state.UnmappedProperties!.Select(p => p.Key));
    }

    [Fact]
    public void Apparent_power_nominal_is_never_used()
    {
        var vars = Vars(("ups.load", "30"), ("ups.power.nominal", "1500"));
        var reading = Map(vars);

        reading.State.Power.Should().BeNull();
        reading.PowerSource.Should().Be(NutPowerSource.None);
        NutSensorMapper.SupportedKeys(vars, null).Should().NotContain(NutStateKeys.Power);
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("-1000", -1000)]
    public void A_zero_or_negative_nominal_is_not_usable(string upsNominal, int configuredNominal)
    {
        var vars = Vars(("ups.load", "30"), ("ups.realpower.nominal", upsNominal));

        Map(vars).PowerSource.Should().Be(NutPowerSource.None);
        Map(vars, configuredNominal).PowerSource.Should().Be(NutPowerSource.None);
        NutSensorMapper.SupportedKeys(vars, configuredNominal).Should().NotContain(NutStateKeys.Power);
    }

    [Theory]
    [InlineData("ups.realpower")]
    [InlineData("ups.load")]
    [InlineData("battery.charge")]
    [InlineData("battery.runtime")]
    [InlineData("output.voltage")]
    public void A_negative_value_is_absent_not_published(string variable)
    {
        var vars = Vars(("ups.realpower", "100"), ("ups.load", "20"), ("ups.realpower.nominal", "1000"),
            ("battery.charge", "90"), ("battery.runtime", "600"), ("output.voltage", "230"));
        vars[variable] = "-1";

        var state = Map(vars).State;

        new double?[] { state.Power, state.Voltage, state.BatteryLevel }.Should().NotContain(v => v < 0);
        state.UnmappedProperties!.Select(p => p.CurrentValue).Should().NotContain(v => v != null && v.StartsWith('-'));
    }

    [Fact]
    public void A_negative_measured_power_falls_back_to_the_estimate()
    {
        var reading = Map(Vars(("ups.realpower", "-5"), ("ups.load", "20"), ("ups.realpower.nominal", "1000")));

        reading.State.Power.Should().Be(200);
        reading.PowerSource.Should().Be(NutPowerSource.Estimated);
    }

    [Fact]
    public void A_negative_load_gives_no_estimate()
    {
        var vars = Vars(("ups.load", "-20"), ("ups.realpower.nominal", "1000"));
        var reading = Map(vars);

        reading.State.Power.Should().BeNull();
        reading.PowerSource.Should().Be(NutPowerSource.None);
        Unmapped(reading, NutStateKeys.Load).Should().BeNull();
    }

    [Fact]
    public void Power_estimated_is_unknown_when_no_power_figure_exists()
    {
        var reading = Map(Vars(("ups.realpower", "n/a")));

        reading.PowerSource.Should().Be(NutPowerSource.None);
        Unmapped(reading, NutStateKeys.PowerEstimated).Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void An_empty_status_leaves_its_flags_unknown(string status)
    {
        var reading = Map(Vars(("ups.status", status)));

        reading.State.BatteryLow.Should().BeNull();
        Unmapped(reading, NutStateKeys.OnBattery).Should().BeNull();
        Unmapped(reading, NutStateKeys.Status).Should().BeNull();
    }
}
