using AwesomeAssertions;
using Reeve.Plugins.MideaAc.Device;

namespace Reeve.Plugins.MideaAc.Tests.Device;

public class MideaAcCapabilitiesTests
{
    private const string RealPayloadHex = "b5071202010113020101140201011502010116020101170201001a020101";

    [Fact]
    public void The_real_unit_reports_heat_cool_dry_auto_and_fan_only()
    {
        var capabilities = Parse(RealPayloadHex);

        capabilities.SupportedModes.Should().BeEquivalentTo(new[]
        {
            MideaOperationMode.Heat,
            MideaOperationMode.Cool,
            MideaOperationMode.Dry,
            MideaOperationMode.Auto,
            MideaOperationMode.FanOnly,
        });
    }

    [Fact]
    public void The_real_unit_reports_eco_turbo_freeze_protection_and_both_swing_axes()
    {
        var capabilities = Parse(RealPayloadHex);

        capabilities.SupportsEco.Should().BeTrue();
        capabilities.SupportsTurbo.Should().BeTrue();
        capabilities.SupportsFreezeProtection.Should().BeTrue();
        capabilities.SupportsVerticalSwing.Should().BeTrue();
        capabilities.SupportsHorizontalSwing.Should().BeTrue();
    }

    [Fact]
    public void Energy_metering_is_reported_present_but_unsupported_and_must_decode_as_unsupported()
    {
        var capabilities = Parse(RealPayloadHex);

        capabilities.SupportsEnergyStatistics.Should().BeFalse();
    }

    [Fact]
    public void The_features_the_unit_does_not_have_all_decode_as_unsupported()
    {
        var capabilities = Parse(RealPayloadHex);

        capabilities.SupportsHumidity.Should().BeFalse();
        capabilities.SupportsAuxElectricHeat.Should().BeFalse();
        capabilities.SupportsSelfClean.Should().BeFalse();
        capabilities.SupportsFilterReminder.Should().BeFalse("0x0217 is reported with value 0");
        capabilities.SupportsDisplayControl.Should().BeFalse("0x0224 is not in the reply at all");
    }

    [Fact]
    public void The_temperature_range_falls_back_to_the_documented_default_and_says_so()
    {
        var capabilities = Parse(RealPayloadHex);

        capabilities.MinTargetTemperature.Should().Be(16);
        capabilities.MaxTargetTemperature.Should().Be(30);
        capabilities.TemperatureRangeCameFromDevice.Should().BeFalse();
    }

    [Fact]
    public void A_device_reported_temperature_range_overrides_the_default_and_is_marked_as_such()
    {
        var capabilities = Parse("b501250206" + "203C22381E40");

        capabilities.MinTargetTemperature.Should().Be(15);
        capabilities.MaxTargetTemperature.Should().Be(32);
        capabilities.TemperatureRangeCameFromDevice.Should().BeTrue();
    }

    [Fact]
    public void Fan_speeds_fall_back_to_the_standard_four_when_the_device_omits_the_capability()
    {
        var capabilities = Parse(RealPayloadHex);

        capabilities.SupportedFanSpeeds.Should().BeEquivalentTo(new[]
        {
            MideaFanSpeed.Low, MideaFanSpeed.Medium, MideaFanSpeed.High, MideaFanSpeed.Auto,
        });
    }

    [Fact]
    public void A_reported_fan_capability_replaces_the_fallback()
    {
        var capabilities = Parse("b50110020109");

        capabilities.SupportedFanSpeeds.Should().Contain(MideaFanSpeed.Silent);
        capabilities.SupportedFanSpeeds.Should().NotContain(MideaFanSpeed.Medium);
    }

    [Fact]
    public void An_unrecognised_capability_id_is_recorded_and_otherwise_ignored()
    {
        var capabilities = Parse("b502" + "12020101" + "EEFF0107");

        capabilities.SupportsEco.Should().BeTrue();
        capabilities.UnknownCapabilityIds.Should().ContainSingle().Which.Should().Be(0xFFEE);
    }

    [Fact]
    public void A_count_larger_than_the_payload_stops_at_the_data_rather_than_reading_past_it()
    {
        var capabilities = Parse("b509" + "12020101");

        capabilities.SupportsEco.Should().BeTrue();
        capabilities.SupportsTurbo.Should().BeFalse();
    }

    [Fact]
    public void A_zero_sized_entry_is_skipped()
    {
        var capabilities = Parse("b502" + "130200" + "12020101");

        capabilities.SupportsEco.Should().BeTrue();
        capabilities.SupportsFreezeProtection.Should().BeFalse();
    }

    [Fact]
    public void A_payload_that_is_not_a_capabilities_reply_is_rejected()
    {
        MideaAcCapabilities.TryParse(Convert.FromHexString("c00146507f7f00"), out _, out var error)
            .Should().BeFalse();
        error.Should().Contain("expected 0xB5");
    }

    [Fact]
    public void Fan_only_is_always_available_even_though_no_capability_advertises_it()
    {
        Parse("b500").SupportedModes.Should().Contain(MideaOperationMode.FanOnly);
    }

    [Fact]
    public void Two_readings_of_the_same_reply_have_the_same_fingerprint()
    {
        var first = Parse(RealPayloadHex);
        var second = Parse(RealPayloadHex);

        first.Fingerprint.Should().Be(second.Fingerprint);
        first.Equals(second).Should().BeFalse(
            "the trap this fingerprint exists for: record equality on collection members is by reference");
    }

    [Fact]
    public void A_unit_that_reports_different_capabilities_gets_a_different_fingerprint()
    {
        var withoutEco = RealPayloadHex.Replace("120201011302", "120201001302", StringComparison.Ordinal);

        Parse(withoutEco).SupportsEco.Should().BeFalse("otherwise this test proves nothing");
        Parse(withoutEco).Fingerprint.Should().NotBe(Parse(RealPayloadHex).Fingerprint);
    }

    [Fact]
    public void The_fingerprint_covers_fields_that_the_log_line_omits()
    {
        var quiet = Parse(RealPayloadHex);
        var withSelfClean = quiet with { SupportsSelfClean = !quiet.SupportsSelfClean };

        withSelfClean.ToString().Should().Be(quiet.ToString(), "self-clean is deliberately not logged");
        withSelfClean.Fingerprint.Should().NotBe(quiet.Fingerprint);
    }

    private static MideaAcCapabilities Parse(string hex)
    {
        MideaAcCapabilities.TryParse(Convert.FromHexString(hex), out var capabilities, out var error)
            .Should().BeTrue(error);
        return capabilities!;
    }
}
