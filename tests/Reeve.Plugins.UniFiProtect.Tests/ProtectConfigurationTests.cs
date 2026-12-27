namespace Reeve.Plugins.UniFiProtect.Tests;

public sealed class ProtectConfigurationTests
{
    private static Dictionary<string, string> Config(string url = "https://192.0.2.1", string key = "k", string? pin = null)
    {
        var config = new Dictionary<string, string>
        {
            [ProtectConfiguration.ControllerUrlKey] = url, [ProtectConfiguration.ApiKeyKey] = key,
        };
        if (pin is not null)
        {
            config[ProtectConfiguration.PinnedCertKey] = pin;
        }

        return config;
    }

    [Fact]
    public void The_console_address_yields_the_api_snapshot_and_stream_addresses()
    {
        ProtectConfiguration.TryRead(Config("https://console.example:8443/"), out var configuration, out _).Should().BeTrue();

        configuration!.ApiBase.Should().Be(new Uri("https://console.example:8443/proxy/protect/integration/v1/"));
        configuration.SocketUri("events").Should().Be(
            new Uri("wss://console.example:8443/proxy/protect/integration/v1/subscribe/events"));
        ProtectConfiguration.SnapshotPath("abc").Should().Be("/proxy/protect/integration/v1/cameras/abc/snapshot");
    }

    [Theory]
    [InlineData("http://192.0.2.1")]
    [InlineData("192.0.2.1")]
    [InlineData("https://user:secret@192.0.2.1")]
    [InlineData("https://192.0.2.1/proxy/protect")]
    [InlineData("https://192.0.2.1/?a=b")]
    public void An_address_that_is_not_a_bare_https_address_is_refused_without_echoing_it(string url)
    {
        ProtectConfiguration.TryRead(Config(url), out _, out var errors).Should().BeFalse();

        errors.Should().ContainSingle().Which.Should().StartWith("ControllerUrl:").And.NotContain("secret");
    }

    [Theory]
    [InlineData("https://010.0.0.1")]
    [InlineData("https://192.0.2.010:8443")]
    [InlineData("https://192.168.1")]
    [InlineData("https://3232235777")]
    [InlineData("https://0x7f.0.0.1/")]
    [InlineData("https://192.0.2.1.")]
    [InlineData("https://１９２.0.2.1")]
    public void An_ip_address_that_can_be_read_in_more_than_one_way_is_refused(string url)
    {
        ProtectConfiguration.TryRead(Config(url), out _, out var errors).Should().BeFalse();

        errors.Should().ContainSingle().Which.Should().StartWith("ControllerUrl:").And.Contain("more than one way");
    }

    [Theory]
    [InlineData("https://0.0.0.0")]
    [InlineData("https://224.0.0.251")]
    [InlineData("https://255.255.255.255:8443")]
    [InlineData("https://[::]")]
    [InlineData("https://[ff02::1]")]
    [InlineData("https://[::ffff:224.0.0.1]")]
    public void An_address_that_is_not_one_device_is_refused(string url)
    {
        ProtectConfiguration.TryRead(Config(url), out _, out var errors).Should().BeFalse();

        errors.Should().ContainSingle().Which.Should().StartWith("ControllerUrl:").And.Contain("multicast");
    }

    [Theory]
    [InlineData("https://192.0.2.1")]
    [InlineData("https://192.0.2.1/")]
    [InlineData("HTTPS://192.0.2.1:8443")]
    [InlineData("https://[2001:db8::1]:8443")]
    [InlineData("https://Console.Example")]
    public void A_plainly_written_address_is_accepted(string url)
        => ProtectConfiguration.TryRead(Config(url), out _, out _).Should().BeTrue();

    [Theory]
    [InlineData("secret\nkey")]
    [InlineData("secret key")]
    [InlineData("secret\u0001key")]
    [InlineData("secretł")]
    public void A_key_no_header_can_carry_is_refused_without_echoing_it(string key)
    {
        ProtectConfiguration.TryRead(Config(key: key), out _, out var errors).Should().BeFalse();

        errors.Should().ContainSingle().Which.Should().StartWith("ApiKey:").And.NotContain("secret");
    }

    [Fact]
    public void A_thumbprint_is_read_whatever_its_separators_and_letter_case()
    {
        var pin = string.Join(":", Enumerable.Repeat("ab", 32));

        ProtectConfiguration.TryRead(Config(pin: pin), out var configuration, out _).Should().BeTrue();

        configuration!.PinnedCertSha256.Should().Be(string.Concat(Enumerable.Repeat("AB", 32)));
    }

    [Theory]
    [InlineData("abcd")]
    [InlineData("zz")]
    public void A_thumbprint_that_is_not_a_sha256_is_refused(string pin)
    {
        ProtectConfiguration.TryRead(Config(pin: pin + new string('0', 10)), out _, out var errors).Should().BeFalse();

        errors.Should().ContainSingle().Which.Should().StartWith("PinnedCertSha256:");
    }

    [Fact]
    public void Every_missing_field_is_named_and_the_key_never_appears_in_the_text_form()
    {
        ProtectConfiguration.TryRead(new Dictionary<string, string>(), out _, out var errors).Should().BeFalse();
        errors.Should().HaveCount(2);

        ProtectConfiguration.TryRead(Config(key: "very-secret-key"), out var configuration, out _).Should().BeTrue();
        configuration!.ToString().Should().NotContain("very-secret-key");
    }
}
