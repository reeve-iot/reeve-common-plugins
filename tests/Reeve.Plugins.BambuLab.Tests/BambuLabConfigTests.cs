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
