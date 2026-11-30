using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.DLNA;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public class DlnaCommandTranslatorTests
{
    [Theory]
    [InlineData(MediaPlayerCommandTokens.Play, "Play")]
    [InlineData(MediaPlayerCommandTokens.Pause, "Pause")]
    [InlineData(MediaPlayerCommandTokens.Stop, "Stop")]
    [InlineData(MediaPlayerCommandTokens.Next, "Next")]
    [InlineData(MediaPlayerCommandTokens.Previous, "Previous")]
    public void Transport_command_maps_to_avtransport_action(string token, string action)
    {
        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Enum("mediaplayer.command", token));
        var wire = DlnaCommandTranslator.Translate(cmd, volumeMax: 100);
        wire.Service.Should().Be(DlnaService.AvTransport);
        wire.Action.Should().Be(action);
        wire.Args.Should().ContainEquivalentOf(("InstanceID", "0"));
        if (action == "Play")
            wire.Args.Should().Contain(("Speed", "1"));
    }

    [Fact]
    public void Volume_percent_maps_to_SetVolume_DesiredVolume()
    {
        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.volume", 50));
        var wire = DlnaCommandTranslator.Translate(cmd, volumeMax: 100);
        wire.Service.Should().Be(DlnaService.RenderingControl);
        wire.Action.Should().Be("SetVolume");
        wire.Args.Should().Contain(("DesiredVolume", "50"));
    }

    [Fact]
    public void Volume_scales_when_device_max_is_not_100()
    {
        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.volume", 50));
        var wire = DlnaCommandTranslator.Translate(cmd, volumeMax: 16);
        wire.Args.Should().Contain(("DesiredVolume", "8"));
    }

    [Fact]
    public void Mute_true_maps_to_SetMute_1()
    {
        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Toggle("mediaplayer.isMuted", true));
        var wire = DlnaCommandTranslator.Translate(cmd, 100);
        wire.Action.Should().Be("SetMute");
        wire.Args.Should().Contain(("DesiredMute", "1"));
    }

    [Fact]
    public void Position_seconds_maps_to_Seek_REL_TIME()
    {
        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.position", 65));
        var wire = DlnaCommandTranslator.Translate(cmd, 100);
        wire.Action.Should().Be("Seek");
        wire.Args.Should().Contain(("Unit", "REL_TIME"));
        wire.Args.Should().Contain(("Target", "0:01:05"));
    }

    [Fact]
    public void Unactionable_command_is_refused()
    {
        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Text("mediaplayer.mediaTitle", "x"));
        var translate = () => DlnaCommandTranslator.Translate(cmd, 100);
        translate.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Source_maps_to_SetAVTransportURI()
    {
        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer,
            DeviceCommandValue.OpenEnum("mediaplayer.source", "http://server/stream.mp3"));
        var wire = DlnaCommandTranslator.Translate(cmd, volumeMax: 100);
        wire.Service.Should().Be(DlnaService.AvTransport);
        wire.Action.Should().Be("SetAVTransportURI");
        wire.Args.Should().Contain(("CurrentURI", "http://server/stream.mp3"));
        wire.Args.Should().Contain(("CurrentURIMetaData", ""));
    }
}
