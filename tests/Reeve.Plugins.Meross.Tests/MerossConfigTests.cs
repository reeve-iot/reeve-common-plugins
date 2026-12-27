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
    public void A_host_that_is_not_a_plain_address_is_refused(string host)
    {
        var act = () => Parse(("Host", host));

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("plug.example")]
    [InlineData("192.0.2.20:8080")]
    [InlineData("[2001:db8::20]:8080")]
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
