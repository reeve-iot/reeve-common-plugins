using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Reeve.Plugins.Broadlink.Tests;

public sealed class BroadlinkConfigTests
{
    private static BroadlinkConfig Parse(params (string Key, string Value)[] values) =>
        BroadlinkConfig.Parse(values.ToDictionary(v => v.Key, v => v.Value), NullLogger.Instance);

    [Fact]
    public void A_bare_address_uses_port_80_and_the_device_default_poll_interval()
    {
        var config = Parse(("Host", " 192.0.2.33 "));

        config.EndPoint.ToString().Should().Be("192.0.2.33:80");
        config.PollInterval.Should().BeNull();
        config.LeaseResourceId.Should().Be("192.0.2.33:80");
    }

    [Theory]
    [InlineData("192.0.2", "four")]
    [InlineData("192.0.2.256", "above 255")]
    [InlineData("192.0.2.033", "leading zero")]
    [InlineData("rm4.local", "four")]
    [InlineData("192.0.2.x", "not a number")]
    public void An_address_that_is_not_plain_dotted_ipv4_is_refused(string host, string reason)
    {
        var act = () => Parse(("Host", host));

        act.Should().Throw<ArgumentException>().WithMessage($"*{reason}*");
    }

    [Fact]
    public void A_missing_address_is_refused()
    {
        var act = () => Parse();

        act.Should().Throw<ArgumentException>().WithMessage("*Host is required*");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("eighty")]
    public void A_port_outside_the_udp_range_is_refused(string port)
    {
        var act = () => Parse(("Host", "192.0.2.33"), ("Port", port));

        act.Should().Throw<ArgumentException>().WithMessage("*Port*");
    }

    [Fact]
    public void A_poll_interval_below_the_floor_is_raised_to_it()
    {
        Parse(("Host", "192.0.2.33"), ("PollIntervalSeconds", "1")).PollInterval.Should().Be(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void A_poll_interval_that_is_not_a_number_is_refused()
    {
        var act = () => Parse(("Host", "192.0.2.33"), ("PollIntervalSeconds", "fast"));

        act.Should().Throw<ArgumentException>().WithMessage("*PollIntervalSeconds*");
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("239.1.1.1")]
    [InlineData("255.255.255.255")]
    public void An_address_that_names_no_single_device_is_refused(string host)
    {
        var act = () => Parse(("Host", host));

        act.Should().Throw<ArgumentException>().WithMessage("*not the address of one device*");
    }

    [Theory]
    [InlineData("121")]
    [InlineData("2147483647")]
    public void A_poll_interval_that_would_outlast_the_devices_watchdog_is_refused(string seconds)
    {
        var act = () => Parse(("Host", "192.0.2.33"), ("PollIntervalSeconds", seconds));

        act.Should().Throw<ArgumentException>().WithMessage("*at most 120*");
    }
}
