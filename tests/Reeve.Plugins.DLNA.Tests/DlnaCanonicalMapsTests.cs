using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.DLNA;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public class DlnaCanonicalMapsTests
{
    [Theory]
    [InlineData("PLAYING", "playing")]
    [InlineData("PAUSED_PLAYBACK", "paused")]
    [InlineData("STOPPED", "idle")]
    [InlineData("TRANSITIONING", "buffering")]
    [InlineData("NO_MEDIA_PRESENT", "idle")]
    public void TransportState_maps_to_canonical(string vendor, string canonical)
    {
        DlnaCanonicalMaps.TransportState.MapOrDefault(vendor, MediaPlayerStateTokens.On)
            .Should().Be(canonical);
    }

    [Theory]
    [InlineData(MediaPlayerCommandTokens.Play, "Play")]
    [InlineData(MediaPlayerCommandTokens.Pause, "Pause")]
    [InlineData(MediaPlayerCommandTokens.Stop, "Stop")]
    [InlineData(MediaPlayerCommandTokens.Next, "Next")]
    [InlineData(MediaPlayerCommandTokens.Previous, "Previous")]
    public void Command_token_maps_to_AVTransport_action(string token, string action)
    {
        DlnaCanonicalMaps.CommandAction.ToWire(token).Should().Be(action);
    }
}
