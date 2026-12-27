using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Reeve.Plugins.HomeKitController.Tests;

public sealed class HomeKitConfigTests
{
    private static HomeKitConfig Parse(params (string Key, string Value)[] fields) =>
        HomeKitConfig.Parse(fields.ToDictionary(field => field.Key, field => field.Value), NullLogger.Instance);

    [Fact]
    public void An_address_alone_leaves_the_port_to_mdns_and_polls_every_minute()
    {
        var config = Parse(("Host", " lamp.example.net "));

        config.Should().Be(new HomeKitConfig("lamp.example.net", null, TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public void A_poll_interval_below_the_floor_is_raised_to_it()
    {
        Parse(("Host", "192.0.2.40"), ("PollIntervalSeconds", "2")).PollInterval.Should().Be(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("Port", "0")]
    [InlineData("Port", "70000")]
    [InlineData("Port", "http")]
    [InlineData("PollIntervalSeconds", "soon")]
    [InlineData("PollIntervalSeconds", "3601")]
    public void A_field_that_is_not_a_usable_number_is_refused(string field, string value)
    {
        var act = () => Parse(("Host", "192.0.2.40"), (field, value));

        act.Should().Throw<ArgumentException>();
    }
}
