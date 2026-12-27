using AwesomeAssertions;
using NSubstitute;
using Zeroconf;

namespace Reeve.Plugins.HomeKitController.Tests;

public sealed class AnnouncementTests
{
    private static IService Announced(params (string Key, string Value)[] properties)
    {
        var service = Substitute.For<IService>();
        service.Port.Returns(40001);
        service.Properties.Returns([properties.ToDictionary(property => property.Key, property => property.Value)]);
        return service;
    }

    [Theory]
    [InlineData("0", false)]
    [InlineData("1", true)]
    [InlineData("2", false)]
    [InlineData("3", true)]
    [InlineData("", false)]
    public void The_feature_flags_tell_whether_the_accessory_has_an_authentication_coprocessor(string flags, bool expected)
    {
        var heard = ZeroconfHapBrowser.Read(["192.0.2.40"], Announced(("id", "AA:BB:CC:DD:EE:FF"), ("ff", flags)));

        heard.HasAuthenticationCoprocessor.Should().Be(expected);
        heard.Id.Should().Be("AA:BB:CC:DD:EE:FF");
        heard.Port.Should().Be(40001);
    }

    [Fact]
    public void An_announcement_without_properties_still_gives_its_port()
    {
        var heard = ZeroconfHapBrowser.Read(["192.0.2.40"], Announced());

        heard.Should().BeEquivalentTo(new HapAdvertisement(["192.0.2.40"], 40001, null));
    }
}
