using AwesomeAssertions;

namespace Reeve.Plugins.BambuLab.Tests;

public sealed class BambuLabConfigTests
{
    private static Dictionary<string, string> Valid() => new()
    {
        [BambuLabConfigKeys.Host] = " 192.0.2.10 ",
        [BambuLabConfigKeys.Serial] = "00m00a000000000",
        [BambuLabConfigKeys.AccessCode] = "12345678",
    };

    [Fact]
    public void A_minimal_configuration_gets_the_defaults()
    {
        var config = BambuLabConfig.Parse(Valid());

        config.Host.Should().Be("192.0.2.10");
        config.Port.Should().Be(8883);
        config.Serial.Should().Be("00M00A000000000");
        config.Name.Should().Be("Bambu Lab 00M00A000000000");
        config.CertificateSha256.Should().BeNull();
        config.LeaseResourceId.Should().Be("bambu:00M00A000000000");
    }

    [Fact]
    public void A_fingerprint_is_accepted_with_or_without_colons()
    {
        var hex = string.Concat(Enumerable.Repeat("ab", 32));
        var withColons = Valid();
        withColons[BambuLabConfigKeys.CertificateSha256] = string.Join(':', Enumerable.Repeat("ab", 32));
        var plain = Valid();
        plain[BambuLabConfigKeys.CertificateSha256] = hex;

        BambuLabConfig.Parse(withColons).CertificateSha256.Should().Be(hex.ToUpperInvariant());
        BambuLabConfig.Parse(plain).CertificateSha256.Should().Be(hex.ToUpperInvariant());
    }

    [Theory]
    [InlineData(BambuLabConfigKeys.Host, "")]
    [InlineData(BambuLabConfigKeys.Host, "mqtts://192.0.2.10")]
    [InlineData(BambuLabConfigKeys.Host, "192.0.2.10:8883")]
    [InlineData(BambuLabConfigKeys.Host, "192.0.2.010")]
    [InlineData(BambuLabConfigKeys.Host, "192.0.522")]
    [InlineData(BambuLabConfigKeys.Host, "3221225994")]
    [InlineData(BambuLabConfigKeys.Host, "0xC0.0.2.10")]
    [InlineData(BambuLabConfigKeys.Host, "0xC000020A")]
    [InlineData(BambuLabConfigKeys.Host, "192.0.2.300")]
    [InlineData(BambuLabConfigKeys.Host, "192.0.2.10.")]
    [InlineData(BambuLabConfigKeys.Host, "[2001:db8::10]:8883")]
    [InlineData(BambuLabConfigKeys.Host, "fe80::1%eth0")]
    [InlineData(BambuLabConfigKeys.Host, "0.0.0.0")]
    [InlineData(BambuLabConfigKeys.Host, "::")]
    [InlineData(BambuLabConfigKeys.Host, "255.255.255.255")]
    [InlineData(BambuLabConfigKeys.Host, "224.0.0.1")]
    [InlineData(BambuLabConfigKeys.Host, "239.255.255.250")]
    [InlineData(BambuLabConfigKeys.Host, "ff02::1")]
    [InlineData(BambuLabConfigKeys.Host, "::ffff:224.0.0.1")]
    [InlineData(BambuLabConfigKeys.Serial, "")]
    [InlineData(BambuLabConfigKeys.Serial, "00M-00A")]
    [InlineData(BambuLabConfigKeys.AccessCode, " ")]
    [InlineData(BambuLabConfigKeys.Port, "0")]
    [InlineData(BambuLabConfigKeys.Port, "70000")]
    [InlineData(BambuLabConfigKeys.CertificateSha256, "abcd")]
    public void An_unusable_value_is_refused(string key, string value)
    {
        var values = Valid();
        values[key] = value;

        var parse = () => BambuLabConfig.Parse(values);

        parse.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("printer.example.test", "printer.example.test:8883")]
    [InlineData("3dprinter", "3dprinter:8883")]
    [InlineData("192.0.2.10", "192.0.2.10:8883")]
    [InlineData("2001:db8::10", "[2001:db8::10]:8883")]
    [InlineData("[2001:DB8:0::10]", "[2001:db8::10]:8883")]
    public void A_host_name_and_a_plain_address_are_accepted(string host, string endpoint)
    {
        var values = Valid();
        values[BambuLabConfigKeys.Host] = host;

        BambuLabConfig.Parse(values).Endpoint.Should().Be(endpoint);
    }

    [Fact]
    public void A_configuration_written_as_text_hides_the_access_code()
    {
        var values = Valid();
        values[BambuLabConfigKeys.AccessCode] = "s3cr3t-code";

        BambuLabConfig.Parse(values).ToString().Should().NotContain("s3cr3t-code").And.Contain("192.0.2.10");
    }

    [Fact]
    public void A_refusal_never_repeats_the_access_code()
    {
        var values = Valid();
        values[BambuLabConfigKeys.AccessCode] = "s3cr3t-code";
        values[BambuLabConfigKeys.Port] = "none";

        var parse = () => BambuLabConfig.Parse(values);

        parse.Should().Throw<ArgumentException>().Which.Message.Should().NotContain("s3cr3t-code");
    }
}
