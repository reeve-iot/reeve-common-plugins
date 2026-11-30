using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.DLNA;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public class DlnaStateMapperTests
{
    private static DlnaStateInputs Inputs() => new()
    {
        TransportState = "PLAYING",
        VolumePercent = 42,
        Muted = false,
        Title = "Song A",
        Artist = "Band B",
        PositionSeconds = 65,
        DurationSeconds = 201,
        Source = "HDMI 1",
    };

    [Fact]
    public void Maps_transport_volume_mute_title_position_to_canonical()
    {
        var d = DlnaStateMapper.Map(Guid.Empty, "uuid:1", "Living Room TV", Inputs());

        d.Should().BeOfType<MediaPlayerDevice>();
        d.State.Should().Be(MediaPlayerStateTokens.Playing);
        d.Volume.Should().Be(42);
        d.IsMuted.Should().Be(false);
        d.MediaTitle.Should().Be("Song A");
        d.MediaArtist.Should().Be("Band B");
        d.Source.Should().Be("HDMI 1");
        d.Online.Should().BeTrue();
    }

    [Fact]
    public void Unknown_transport_state_falls_back_to_on()
    {
        var inp = Inputs(); inp.TransportState = "WEIRD_VENDOR_STATE";
        DlnaStateMapper.Map(Guid.Empty, "uuid:1", "n", inp).State.Should().Be(MediaPlayerStateTokens.On);
    }

    [Fact]
    public void No_media_present_maps_to_idle()
    {
        var inp = Inputs(); inp.TransportState = "NO_MEDIA_PRESENT";
        DlnaStateMapper.Map(Guid.Empty, "uuid:1", "n", inp).State.Should().Be(MediaPlayerStateTokens.Idle);
    }

    [Fact]
    public void Null_volume_is_omitted_not_zeroed()
    {
        var inp = Inputs(); inp.VolumePercent = null;
        DlnaStateMapper.Map(Guid.Empty, "uuid:1", "n", inp).Volume.Should().BeNull();
    }
}
