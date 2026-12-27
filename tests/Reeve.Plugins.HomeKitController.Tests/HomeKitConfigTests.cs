using System.Net;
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
    public void A_field_that_is_not_a_usable_number_is_refused(string field, string value)
    {
        var act = () => Parse(("Host", "192.0.2.40"), (field, value));

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Before_pairing_the_accessory_is_the_one_advertised_at_the_configured_address()
    {
        var lamp = new HapAdvertisement(["192.0.2.40"], 40001, "11:11:11:11:11:11");
        var bridge = new HapAdvertisement(["192.0.2.41", "2001:db8::41"], 40002, "22:22:22:22:22:22");

        var selected = HapAdvertisementSelector.Select([lamp, bridge], [IPAddress.Parse("2001:db8::41")], accessoryPairingId: null);

        selected.Should().Be(bridge);
    }

    [Fact]
    public void An_accessory_heard_on_several_interfaces_is_still_one_accessory()
    {
        var heard = new HapAdvertisement(["192.0.2.40"], 40001, "11:11:11:11:11:11");
        var again = new HapAdvertisement(["192.0.2.40"], 40001, "11:11:11:11:11:11");

        HapAdvertisementSelector.Select([heard, again], [IPAddress.Parse("192.0.2.40")], accessoryPairingId: null).Should().Be(heard);
    }

    [Fact]
    public void Two_accessories_at_one_address_are_not_guessed_between()
    {
        var first = new HapAdvertisement(["192.0.2.40"], 40001, "11:11:11:11:11:11");
        var second = new HapAdvertisement(["192.0.2.40"], 40002, "22:22:22:22:22:22");

        HapAdvertisementSelector.Select([first, second], [IPAddress.Parse("192.0.2.40")], accessoryPairingId: null).Should().BeNull();
    }

    [Fact]
    public void After_pairing_the_accessory_is_found_by_its_identifier_whatever_its_address()
    {
        var moved = new HapAdvertisement(["192.0.2.99"], 40009, "aa:bb:cc:dd:ee:ff");
        var other = new HapAdvertisement(["192.0.2.40"], 40001, "11:11:11:11:11:11");

        var selected = HapAdvertisementSelector.Select([other, moved], [IPAddress.Parse("192.0.2.40")], "AA:BB:CC:DD:EE:FF");

        selected.Should().Be(moved);
    }
}
