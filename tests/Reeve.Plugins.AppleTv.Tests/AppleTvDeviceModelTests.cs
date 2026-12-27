using AppleTvControlLibrary.Protocol;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.AppleTv.Links;
using Reeve.Plugins.AppleTv.Support;
using Xunit;

namespace Reeve.Plugins.AppleTv.Tests;

public sealed class AppleTvDeviceModelTests
{
    private static AppleTvReading Reading(SystemStatus status, NowPlaying? nowPlaying) =>
        new(status, null, null, new Dictionary<string, string> { ["com.netflix.Netflix"] = "Netflix" }, nowPlaying);

    private static MediaPlayerDevice Device(AppleTvReading reading) => AppleTvDeviceModel.Canonical("tv", "TV", reading);

    [Theory]
    [InlineData(SystemStatus.Asleep, null, false)]
    [InlineData(SystemStatus.Asleep, true, false)]
    [InlineData(SystemStatus.Screensaver, null, true)]
    [InlineData(SystemStatus.Idle, false, true)]
    [InlineData(SystemStatus.Unknown, true, true)]
    [InlineData(SystemStatus.Unknown, false, false)]
    [InlineData(SystemStatus.Unknown, null, null)]
    public void Companion_tells_the_power_and_AirPlay_fills_in_when_it_does_not(SystemStatus status, bool? poweredOn, bool? expected)
    {
        Device(Reading(status, new NowPlaying(PlaybackPhase.Idle) { PoweredOn = poweredOn })).IsOn.Should().Be(expected);
    }

    [Fact]
    public void Without_AirPlay_and_without_a_power_state_the_state_is_absent()
    {
        var device = Device(Reading(SystemStatus.Unknown, null));

        device.State.Should().BeNull();
        device.IsOn.Should().BeNull();
    }

    [Fact]
    public void A_stopped_player_is_idle()
    {
        Device(Reading(SystemStatus.Awake, new NowPlaying(PlaybackPhase.Stopped))).State.Should().Be("idle");
    }

    [Fact]
    public void An_app_the_list_does_not_name_is_a_property_and_no_source()
    {
        var device = Device(Reading(SystemStatus.Awake, new NowPlaying(PlaybackPhase.Playing) { AppId = "com.apple.TVAirPlay", AppName = "AirPlay" }));

        device.Source.Should().BeNull();
        device.Property(AppleTvDeviceModel.AppKey).Should().Be("AirPlay");
    }

    [Fact]
    public void What_the_Apple_TV_does_not_tell_is_no_property()
    {
        var device = Device(Reading(SystemStatus.Awake, new NowPlaying(PlaybackPhase.Playing) { Title = "Film" }));

        device.UnmappedProperties.Should().BeNullOrEmpty();
        device.Position.Should().BeNull();
        device.Volume.Should().BeNull();
    }

    [Fact]
    public void Two_apps_with_one_name_are_one_source_that_launches_the_first()
    {
        var ids = AppleTvDeviceModel.AppIdsByName(new Dictionary<string, string> { ["b.tv"] = "TV", ["a.tv"] = "TV", ["c.music"] = "Music" });

        ids.Keys.Should().Equal("Music", "TV");
        ids["TV"].Should().Be("a.tv");
    }

    [Fact]
    public void Without_AirPlay_the_descriptor_offers_neither_stop_nor_what_plays()
    {
        var capabilities = AppleTvDeviceModel.Descriptor(new AppleTvShape(["Netflix"], HasVolume: false, HasNowPlaying: false)).Capabilities;

        capabilities.Select(c => c.Key).Should().BeEquivalentTo("mediaplayer.isOn", "mediaplayer.state", "mediaplayer.command", "mediaplayer.source");
        capabilities.Single(c => c.Key == "mediaplayer.command").AllowedTokens.Should().NotContain("stop");
    }
}
