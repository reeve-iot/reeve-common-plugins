using AwesomeAssertions;
using Xunit;

namespace Reeve.Plugins.Reolink.Tests;

public class ConfigTests
{
    private static Dictionary<string, string> Valid() => new()
    {
        [ReolinkConfig.HostKey] = " 192.0.2.10 ",
        [ReolinkConfig.UsernameKey] = "admin",
        [ReolinkConfig.PasswordKey] = " secret ",
    };

    [Fact]
    public void The_smallest_configuration_talks_http_on_port_80_and_pulls_the_main_stream()
    {
        ReolinkConfig.TryRead(Valid(), out var config, out var errors).Should().BeTrue();

        errors.Should().BeEmpty();
        config!.ApiEndpoint.Should().Be(new Uri("http://192.0.2.10/cgi-bin/api.cgi"));
        config.StreamAddress(0).Should().Be(new Uri("rtsp://192.0.2.10:554/Preview_01_main"));
        config.Password.Should().Be(" secret ");
    }

    [Fact]
    public void Https_defaults_to_port_443_and_takes_a_fingerprint_in_any_common_notation()
    {
        var raw = Valid();
        raw[ReolinkConfig.UseHttpsKey] = "true";
        raw[ReolinkConfig.CertificateSha256Key] = string.Join(':', Enumerable.Repeat("ab", 32));

        ReolinkConfig.TryRead(raw, out var config, out _).Should().BeTrue();

        config!.ApiEndpoint.Should().Be(new Uri("https://192.0.2.10/cgi-bin/api.cgi"));
        config.CertificateSha256.Should().Be(string.Concat(Enumerable.Repeat("AB", 32)));
    }

    [Fact]
    public void A_bracketed_ipv6_address_is_accepted()
    {
        var raw = Valid();
        raw[ReolinkConfig.HostKey] = "[2001:db8::10]";
        raw[ReolinkConfig.PortKey] = "8080";

        ReolinkConfig.TryRead(raw, out var config, out _).Should().BeTrue();

        config!.ApiEndpoint.Should().Be(new Uri("http://[2001:db8::10]:8080/cgi-bin/api.cgi"));
    }

    [Theory]
    [InlineData(ReolinkConfig.HostKey, "http://192.0.2.10")]
    [InlineData(ReolinkConfig.HostKey, "192.0.2.10:80")]
    [InlineData(ReolinkConfig.HostKey, "fe80::1%eth0")]
    [InlineData(ReolinkConfig.HostKey, "")]
    [InlineData(ReolinkConfig.HostKey, "192.0.2.010")]
    [InlineData(ReolinkConfig.HostKey, "192.0.2.09")]
    [InlineData(ReolinkConfig.HostKey, "192.0.10")]
    [InlineData(ReolinkConfig.HostKey, "3221225994")]
    [InlineData(ReolinkConfig.HostKey, "192.0.2.0x0a")]
    [InlineData(ReolinkConfig.HostKey, "192.0.2.300")]
    [InlineData(ReolinkConfig.HostKey, "192.0.2.10.")]
    [InlineData(ReolinkConfig.HostKey, "[192.0.2.10]")]
    [InlineData(ReolinkConfig.HostKey, "0.0.0.0")]
    [InlineData(ReolinkConfig.HostKey, "224.0.0.1")]
    [InlineData(ReolinkConfig.HostKey, "239.255.255.250")]
    [InlineData(ReolinkConfig.HostKey, "255.255.255.255")]
    [InlineData(ReolinkConfig.HostKey, "::")]
    [InlineData(ReolinkConfig.HostKey, "ff02::1")]
    [InlineData(ReolinkConfig.HostKey, "::ffff:224.0.0.1")]
    [InlineData(ReolinkConfig.PortKey, "0")]
    [InlineData(ReolinkConfig.PortKey, "70000")]
    [InlineData(ReolinkConfig.RtspPortKey, "rtsp")]
    [InlineData(ReolinkConfig.UseHttpsKey, "yes")]
    [InlineData(ReolinkConfig.StreamKey, "ext")]
    [InlineData(ReolinkConfig.UsernameKey, " ")]
    [InlineData(ReolinkConfig.PasswordKey, "")]
    [InlineData(ReolinkConfig.CertificateSha256Key, "AB:CD")]
    public void A_value_that_cannot_be_used_is_refused_naming_its_field(string key, string value)
    {
        var raw = Valid();
        raw[ReolinkConfig.UseHttpsKey] = key == ReolinkConfig.CertificateSha256Key ? "true" : "false";
        raw[key] = value;

        ReolinkConfig.TryRead(raw, out var config, out var errors).Should().BeFalse();

        config.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().StartWith(key + ":");
    }

    [Theory]
    [InlineData("camera-2")]
    [InlineData("cam1.example.com")]
    [InlineData("2001:db8::10")]
    [InlineData("2001:0DB8:0:0::0010", "2001:db8::10")]
    public void A_host_name_or_an_ipv6_address_is_accepted(string host, string? canonical = null)
    {
        var raw = Valid();
        raw[ReolinkConfig.HostKey] = host;

        ReolinkConfig.TryRead(raw, out var config, out _).Should().BeTrue();

        config!.Host.Should().Be(canonical ?? host);
    }

    [Fact]
    public void A_fingerprint_without_https_is_refused()
    {
        var raw = Valid();
        raw[ReolinkConfig.CertificateSha256Key] = new string('a', 64);

        ReolinkConfig.TryRead(raw, out _, out var errors).Should().BeFalse();

        errors.Should().ContainSingle().Which.Should().StartWith(ReolinkConfig.CertificateSha256Key);
    }

    [Fact]
    public void No_message_and_no_text_form_repeats_the_password()
    {
        var raw = Valid();
        raw[ReolinkConfig.PasswordKey] = "hunter2-secret";
        raw[ReolinkConfig.PortKey] = "x";

        ReolinkConfig.TryRead(raw, out _, out var errors);
        raw.Remove(ReolinkConfig.PortKey);
        ReolinkConfig.TryRead(raw, out var config, out _);

        string.Join(' ', errors).Should().NotContain("hunter2-secret");
        config!.ToString().Should().NotContain("hunter2-secret");
    }
}
