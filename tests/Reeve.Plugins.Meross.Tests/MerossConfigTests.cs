using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Reeve.Plugins.Meross.Tests;

public sealed class MerossConfigTests
{
    private static MerossConfig Parse(params (string Key, string Value)[] values) =>
        MerossConfig.Parse(values.ToDictionary(v => v.Key, v => v.Value), NullLogger.Instance);

    [Fact]
    public void Defaults_apply_when_only_the_host_is_set()
    {
        var config = Parse(("Host", " 192.0.2.20 "));

        config.Host.Should().Be("192.0.2.20");
        config.Key.Should().BeEmpty();
        config.PollInterval.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://192.0.2.20")]
    [InlineData("192.0.2.20/config")]
    [InlineData("user@192.0.2.20")]
    [InlineData("192.0.2.020")]
    [InlineData("127.1")]
    [InlineData("0xC0000214")]
    [InlineData("192.0.2.0x14")]
    [InlineData("3221225996")]
    [InlineData("192.0.2.256")]
    [InlineData("1.2.3.4.5")]
    [InlineData("１９２.0.2.20")]
    [InlineData("192.0.2.020:8080")]
    [InlineData("192.0.2.20\\x")]
    [InlineData("2001:db8::20")]
    [InlineData("-x")]
    [InlineData("0.0.0.0")]
    [InlineData("255.255.255.255")]
    [InlineData("224.0.0.1")]
    [InlineData("239.255.255.250:80")]
    [InlineData("[::]")]
    [InlineData("[ff02::1]")]
    [InlineData("[::ffff:224.0.0.1]")]
    [InlineData("plug.example:")]
    [InlineData("plug.example:0")]
    [InlineData("plug.example:65536")]
    public void A_host_that_is_not_a_plain_address_is_refused(string host)
    {
        var act = () => Parse(("Host", host));

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("plug.example")]
    [InlineData("192.0.2.20:8080")]
    [InlineData("[2001:db8::20]:8080")]
    [InlineData("[::ffff:192.0.2.20]")]
    [InlineData("0x14.example")]
    public void A_host_name_or_an_address_with_a_port_is_accepted(string host)
    {
        Parse(("Host", host)).Host.Should().Be(host);
    }

    [Fact]
    public void A_poll_interval_below_the_floor_is_raised_to_it()
    {
        Parse(("Host", "192.0.2.20"), ("PollIntervalSeconds", "1")).PollInterval.Should().Be(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("soon")]
    [InlineData("86401")]
    [InlineData("2147483647")]
    public void A_poll_interval_that_is_not_a_positive_number_is_refused(string value)
    {
        var act = () => Parse(("Host", "192.0.2.20"), ("PollIntervalSeconds", value));

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void The_key_is_absent_from_the_text_that_is_logged()
    {
        Parse(("Host", "192.0.2.20"), ("Key", "s3cret-key")).ToString().Should().NotContain("s3cret-key");
    }
}
