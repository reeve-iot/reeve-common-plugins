using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Plugins.MideaAc;

namespace Reeve.Plugins.MideaAc.Tests;

public class MideaAcConfigTests
{
    private const string ValidToken =
        "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff" +
        "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    private const string ValidKey = "0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0";

    private const string ValidDeviceId = "123456789012345";

    private static Dictionary<string, string> Minimal() => new() { ["DeviceIp"] = "192.0.2.33" };

    private static Dictionary<string, string> WithCredentials()
    {
        var c = Minimal();
        c["DeviceId"] = ValidDeviceId;
        c["Token"] = ValidToken;
        c["Key"] = ValidKey;
        return c;
    }

    [Fact]
    public void Minimal_config_applies_documented_defaults()
    {
        var cfg = MideaAcConfig.Parse(Minimal());

        cfg.DeviceIp.Should().Be(IPAddress.Parse("192.0.2.33"));
        cfg.Port.Should().Be(6444);
        cfg.PollInterval.Should().Be(TimeSpan.FromSeconds(60));
        cfg.FriendlyName.Should().StartWith("AC - ");
        cfg.MideaRegion.Should().Be("DE");
        cfg.HasManualCredentials.Should().BeFalse();
    }

    [Fact]
    public void Field_lookup_is_case_insensitive()
    {
        var cfg = MideaAcConfig.Parse(new Dictionary<string, string> { ["deviceip"] = "10.0.0.5" });

        cfg.DeviceIp.Should().Be(IPAddress.Parse("10.0.0.5"));
    }


    [Fact]
    public void Missing_device_ip_is_rejected()
    {
        var act = () => MideaAcConfig.Parse(new Dictionary<string, string>());

        act.Should().Throw<ArgumentException>().WithMessage("*DeviceIp is required*");
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("999.1.1.1")]
    [InlineData("192.0.2.33.1")]
    [InlineData("192.168..33")]
    [InlineData("192.0.2.x")]
    public void Malformed_device_ip_is_rejected(string raw)
    {
        var act = () => MideaAcConfig.Parse(new Dictionary<string, string> { ["DeviceIp"] = raw });

        act.Should().Throw<ArgumentException>().WithMessage("*not a valid IP address*");
    }

    [Theory]
    [InlineData("192.0.2")]
    [InlineData("10.5")]
    [InlineData("1")]
    public void Inet_aton_shorthand_is_rejected_rather_than_silently_expanded(string raw)
    {
        var act = () => MideaAcConfig.Parse(new Dictionary<string, string> { ["DeviceIp"] = raw });

        act.Should().Throw<ArgumentException>().WithMessage("*four dot-separated octets*");
    }

    [Theory]
    [InlineData("192.000.002.033")]
    [InlineData("010.0.0.1")]
    public void Zero_padded_octets_are_rejected_because_they_would_be_read_as_octal(string raw)
    {
        var act = () => MideaAcConfig.Parse(new Dictionary<string, string> { ["DeviceIp"] = raw });

        act.Should().Throw<ArgumentException>().WithMessage("*leading zero*");
    }

    [Fact]
    public void Strict_parser_still_accepts_a_plain_dotted_quad_with_a_legitimate_zero_octet()
    {
        var cfg = MideaAcConfig.Parse(new Dictionary<string, string> { ["DeviceIp"] = "10.0.0.1" });

        cfg.DeviceIp.Should().Be(IPAddress.Parse("10.0.0.1"));
    }

    [Fact]
    public void Ipv6_is_accepted()
    {
        var cfg = MideaAcConfig.Parse(new Dictionary<string, string> { ["DeviceIp"] = "fd00::1" });

        cfg.DeviceIp.Should().Be(IPAddress.Parse("fd00::1"));
    }

    [Fact]
    public void Token_of_wrong_length_is_rejected_and_the_message_states_the_shape_not_the_value()
    {
        var c = WithCredentials();
        c["Token"] = ValidKey;

        var act = () => MideaAcConfig.Parse(c);

        var ex = act.Should().Throw<ArgumentException>().Which;
        ex.Message.Should().Contain("128").And.Contain("64");
        ex.Message.Should().NotContain(ValidKey, "a validation message must never carry the secret it rejected");
    }

    [Fact]
    public void Non_hex_key_is_rejected_without_echoing_it()
    {
        var c = WithCredentials();
        c["Key"] = new string('z', 64);

        var act = () => MideaAcConfig.Parse(c);

        var ex = act.Should().Throw<ArgumentException>().Which;
        ex.Message.Should().Contain("hexadecimal");
        ex.Message.Should().NotContain("zzz");
    }

    [Fact]
    public void Device_id_is_parsed_as_64_bit_because_real_ids_overflow_int32()
    {
        var cfg = MideaAcConfig.Parse(WithCredentials());

        cfg.DeviceId.Should().Be(123_456_789_012_345UL);
        cfg.DeviceId.Should().BeGreaterThan(int.MaxValue, "real device ids of this length do not fit in Int32");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("not-a-number")]
    public void Invalid_device_id_is_rejected(string raw)
    {
        var c = WithCredentials();
        c["DeviceId"] = raw;

        var act = () => MideaAcConfig.Parse(c);

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("Token", "Key")]
    [InlineData("Key", "Token")]
    public void Half_a_credential_pair_is_rejected_naming_what_is_missing(string supplied, string missing)
    {
        var c = Minimal();
        c[supplied] = supplied == "Token" ? ValidToken : ValidKey;

        var act = () => MideaAcConfig.Parse(c);

        var ex = act.Should().Throw<ArgumentException>().Which;
        ex.Message.Should().Contain(supplied).And.Contain(missing);
        ex.Message.Should().NotContain(ValidToken).And.NotContain(ValidKey);
    }

    [Fact]
    public void A_device_id_without_a_credential_pair_is_accepted_and_means_the_cloud_path()
    {
        var c = Minimal();
        c["DeviceId"] = "123456789012345";

        var cfg = MideaAcConfig.Parse(c);

        cfg.DeviceId.Should().Be(123456789012345);
        cfg.HasManualCredentials.Should().BeFalse();
        cfg.NeedsCloudCredentials.Should().BeTrue();
    }

    [Fact]
    public void A_credential_pair_without_a_device_id_is_accepted_and_stays_cloud_free()
    {
        var c = Minimal();
        c["Token"] = ValidToken;
        c["Key"] = ValidKey;

        var cfg = MideaAcConfig.Parse(c);

        cfg.DeviceId.Should().BeNull();
        cfg.HasManualCredentials.Should().BeTrue();
        cfg.NeedsCloudCredentials.Should().BeFalse();
    }

    [Fact]
    public void Complete_credential_triple_is_accepted()
    {
        var cfg = MideaAcConfig.Parse(WithCredentials());

        cfg.HasManualCredentials.Should().BeTrue();
        cfg.Token.Should().Be(ValidToken);
        cfg.Key.Should().Be(ValidKey);
    }

    [Fact]
    public void Hex_credentials_are_normalised_to_lower_case()
    {
        var c = WithCredentials();
        c["Token"] = ValidToken.ToUpperInvariant();

        var cfg = MideaAcConfig.Parse(c);

        cfg.Token.Should().Be(ValidToken);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("70000")]
    [InlineData("nope")]
    public void Invalid_port_is_rejected(string raw)
    {
        var c = Minimal();
        c["Port"] = raw;

        var act = () => MideaAcConfig.Parse(c);

        act.Should().Throw<ArgumentException>();
    }


    [Fact]
    public void Poll_interval_below_the_device_floor_is_raised_and_warned_about_but_does_not_fail()
    {
        var logger = Substitute.For<ILogger>();
        var c = Minimal();
        c["PollIntervalSeconds"] = "5";

        var cfg = MideaAcConfig.Parse(c, logger);

        cfg.PollInterval.Should().Be(TimeSpan.FromSeconds(MideaAcConfig.MinPollSeconds));
        logger.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log)).Should().ContainSingle();
    }

    [Fact]
    public void Poll_interval_above_the_floor_is_honoured_verbatim()
    {
        var c = Minimal();
        c["PollIntervalSeconds"] = "120";

        MideaAcConfig.Parse(c).PollInterval.Should().Be(TimeSpan.FromSeconds(120));
    }

    [Fact]
    public void Non_numeric_poll_interval_is_rejected()
    {
        var c = Minimal();
        c["PollIntervalSeconds"] = "soon";

        var act = () => MideaAcConfig.Parse(c);

        act.Should().Throw<ArgumentException>();
    }


    [Fact]
    public void ToString_never_reveals_token_key_or_cloud_password()
    {
        var c = WithCredentials();
        c["MideaPassword"] = "hunter2";

        var rendered = MideaAcConfig.Parse(c).ToString();

        rendered.Should().NotContain(ValidToken);
        rendered.Should().NotContain(ValidKey);
        rendered.Should().NotContain("hunter2");
        rendered.Should().Contain("(set, redacted)");
        rendered.Should().Contain("192.0.2.33").And.Contain("123456789012345");
    }

    [Fact]
    public void ToString_marks_absent_secrets_distinctly_from_present_ones()
    {
        var rendered = MideaAcConfig.Parse(Minimal()).ToString();

        rendered.Should().Contain("Token = (none)");
        rendered.Should().NotContain("(set, redacted)");
    }

    [Fact]
    public void ToString_masks_the_cloud_account_email()
    {
        var c = Minimal();
        c["MideaAccount"] = "jane.doe@example.com";
        c["MideaPassword"] = "hunter2";

        var rendered = MideaAcConfig.Parse(c).ToString();

        rendered.Should().NotContain("jane.doe");
        rendered.Should().Contain("MideaAccount = j***@example.com");
    }

    [Theory]
    [InlineData(null, "(none)")]
    [InlineData("jane@example.com", "j***@example.com")]
    [InlineData("no-at-sign", "(set, redacted)")]
    [InlineData("@example.com", "(set, redacted)")]
    public void The_account_mask_keeps_only_the_first_character_and_the_domain(string? account, string expected)
    {
        MideaAcConfig.Masked(account).Should().Be(expected);
    }
}
