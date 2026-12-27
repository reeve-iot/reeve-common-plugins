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
        configuration.SnapshotPath("abc").Should().Be("/proxy/protect/integration/v1/cameras/abc/snapshot");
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
