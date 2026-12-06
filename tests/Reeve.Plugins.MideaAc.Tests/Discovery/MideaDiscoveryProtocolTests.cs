using System.Net;
using AwesomeAssertions;
using Reeve.Plugins.MideaAc.Discovery;

namespace Reeve.Plugins.MideaAc.Tests.Discovery;

public class MideaDiscoveryProtocolTests
{
    private const ulong KnownDeviceId = 123456789012345;
    private const string KnownSerial = "000000P0000000Q1AABBCCDDEEFF0000";
    private const string KnownSsid = "net_ac_EEFF";

    [Fact]
    public void The_probe_is_the_exact_72_byte_constant_the_device_answers()
    {
        var vector = GoldenVectors.DiscoveryProbe.Single();

        MideaDiscoveryProtocol.Probe.ToArray().Should().Equal(vector.Bytes);
        MideaDiscoveryProtocol.Probe.Length.Should().Be(72);

        MideaDiscoveryProtocol.Probe[57].Should().Be(0x6e);
    }

    [Fact]
    public void The_captured_reply_decodes_field_for_field_at_the_captured_offsets()
    {
        var vector = GoldenVectors.DiscoveryReply.Single();

        var parsed = MideaDiscoveryProtocol.TryParseReply(vector.Bytes, out var device, out var error);

        parsed.Should().BeTrue("the captured reply must parse; error was: {0}", error);
        device!.DeviceId.Should().Be(KnownDeviceId);
        device.DeviceType.Should().Be(0xAC);
        device.ProtocolVersion.Should().Be(3);
        device.ReportedAddress.Should().Be(IPAddress.Parse("192.0.2.33"));
        device.Port.Should().Be(6444);
        device.SerialNumber.Should().Be(KnownSerial);
        device.Ssid.Should().Be(KnownSsid);
        device.IsAirConditioner.Should().BeTrue();
        device.IsSupportedProtocolVersion.Should().BeTrue();
    }

    [Fact]
    public void The_appliance_type_comes_from_the_ssid_not_from_a_type_byte()
    {
        var vector = GoldenVectors.DiscoveryReply.Single();

        _ = MideaDiscoveryProtocol.TryParseReply(vector.Bytes, out var device, out _);

        device!.Ssid.Split('_')[1].Should().BeEquivalentTo("ac");
        device.DeviceType.Should().Be(0xAC, "'ac' read as hex is the appliance type");
    }

    [Theory]
    [InlineData("", "is 0 bytes")]
    [InlineData("aa", "is 1 bytes")]
    [InlineData("dead", "neither 5a5a")]
    [InlineData("8370", "too short")]
    public void A_datagram_that_is_not_a_midea_discovery_reply_is_rejected_with_a_reason(string hex, string expectedFragment)
    {
        var parsed = MideaDiscoveryProtocol.TryParseReply(Convert.FromHexString(hex), out var device, out var error);

        parsed.Should().BeFalse();
        device.Should().BeNull();
        error.Should().NotBeNull().And.Subject.As<string>().Should().Contain(expectedFragment);
    }

    [Fact]
    public void Every_truncation_of_the_real_reply_is_refused_without_throwing()
    {
        var full = GoldenVectors.DiscoveryReply.Single().Bytes;

        for (var length = 0; length < full.Length; length++)
        {
            var act = () => MideaDiscoveryProtocol.TryParseReply(full.AsSpan(..length), out _, out _);

            act.Should().NotThrow("truncation at {0} bytes must be handled, not thrown", length);
            MideaDiscoveryProtocol.TryParseReply(full.AsSpan(..length), out var device, out var error)
                .Should().BeFalse("a {0}-byte prefix is not a complete reply", length);
            device.Should().BeNull();
            error.Should().NotBeNullOrWhiteSpace();
        }
    }

    [Fact]
    public void A_reply_carrying_device_id_zero_is_refused_rather_than_passed_on()
    {
        var full = GoldenVectors.DiscoveryReply.Single().Bytes;
        var zeroed = full.ToArray();

        for (var i = 0; i < 6; i++)
        {
            zeroed[8 + 20 + i] = 0;
        }

        var parsed = MideaDiscoveryProtocol.TryParseReply(zeroed, out var device, out var error);

        parsed.Should().BeFalse();
        device.Should().BeNull();
        error.Should().Contain("device id 0");
    }

    [Theory]
    [InlineData("net_ac_EEFF", "net_ac_EEFF")]
    [InlineData("net_ac\r\nFORGED log line", "net_ac??FORGED log line")]
    [InlineData("net\u001b[31m_ac", "net?[31m_ac")]
    public void Control_characters_in_an_ssid_are_replaced_before_it_reaches_logs(string raw, string expected)
    {
        MideaDiscoveryProtocol.Printable(raw).Should().Be(expected);
    }
}
