using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.Cast;
using Xunit;

public sealed class CastCommandTranslatorTests
{
    private static readonly CastAppCatalog Apps = new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["YouTube"] = "233637DE",
    });

    [Theory]
    [InlineData("play", "PLAY")]
    [InlineData("pause", "PAUSE")]
    [InlineData("stop", "STOP")]
    [InlineData("next", "QUEUE_NEXT")]
    [InlineData("previous", "QUEUE_PREV")]
    public void Transport_command_maps_to_media_namespace_type_with_session_id(string token, string expectedType)
    {
        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Enum("mediaplayer.command", token));
        var wire = CastCommandTranslator.Translate(cmd, Apps, mediaSessionId: 7);
        wire.Namespace.Should().Be(CastNamespaces.Media);
        var root = JsonDocument.Parse(wire.Json).RootElement;
        root.GetProperty("type").GetString().Should().Be(expectedType);
        root.GetProperty("mediaSessionId").GetInt32().Should().Be(7);
    }

    [Theory]
    [InlineData("play")]
    [InlineData("pause")]
    [InlineData("stop")]
    [InlineData("next")]
    [InlineData("previous")]
    public void Transport_command_without_a_media_session_is_refused(string token)
    {
        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Enum("mediaplayer.command", token));
        var translate = () => CastCommandTranslator.Translate(cmd, Apps, mediaSessionId: null);
        translate.Should().Throw<InvalidOperationException>().WithMessage("*no active media session*");
    }

    [Fact]
    public void Volume_percent_maps_to_set_volume_level()
    {
        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.volume", 60));
        var wire = CastCommandTranslator.Translate(cmd, Apps);
        wire.Namespace.Should().Be(CastNamespaces.Receiver);
        var root = JsonDocument.Parse(wire.Json).RootElement;
        root.GetProperty("type").GetString().Should().Be("SET_VOLUME");
        root.GetProperty("volume").GetProperty("level").GetDouble().Should().BeApproximately(0.6, 1e-9);
    }

    [Fact]
    public void Mute_maps_to_set_volume_muted()
    {
        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Toggle("mediaplayer.isMuted", true));
        var wire = CastCommandTranslator.Translate(cmd, Apps);
        JsonDocument.Parse(wire.Json).RootElement.GetProperty("volume").GetProperty("muted").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void Position_maps_to_media_seek_with_session_id()
    {
        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.position", 45));
        var wire = CastCommandTranslator.Translate(cmd, Apps, mediaSessionId: 7);
        wire.Namespace.Should().Be(CastNamespaces.Media);
        var root = JsonDocument.Parse(wire.Json).RootElement;
        root.GetProperty("type").GetString().Should().Be("SEEK");
        root.GetProperty("currentTime").GetDouble().Should().Be(45.0);
        root.GetProperty("mediaSessionId").GetInt32().Should().Be(7);
    }

    [Fact]
    public void Seek_without_a_media_session_is_refused()
    {
        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.position", 45));
        var translate = () => CastCommandTranslator.Translate(cmd, Apps, mediaSessionId: null);
        translate.Should().Throw<InvalidOperationException>().WithMessage("*no active media session*");
    }

    [Fact]
    public void Source_resolves_displayName_to_launch_appId()
    {
        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.OpenEnum("mediaplayer.source", "YouTube"));
        var wire = CastCommandTranslator.Translate(cmd, Apps);
        wire.Namespace.Should().Be(CastNamespaces.Receiver);
        var root = JsonDocument.Parse(wire.Json).RootElement;
        root.GetProperty("type").GetString().Should().Be("LAUNCH");
        root.GetProperty("appId").GetString().Should().Be("233637DE");
    }

    [Fact]
    public void Unknown_source_is_refused()
    {
        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.OpenEnum("mediaplayer.source", "NeverSeenApp"));
        var translate = () => CastCommandTranslator.Translate(cmd, Apps);
        translate.Should().Throw<InvalidOperationException>().WithMessage("*'NeverSeenApp'*");
    }

    [Fact]
    public void Command_without_a_cast_value_is_refused()
    {
        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("light.brightness", 10));
        var translate = () => CastCommandTranslator.Translate(cmd, Apps);
        translate.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData("233637de")]
    [InlineData("233637DE")]
    public void Raw_appId_source_launches_with_canonical_casing(string rawInput)
    {
        var catalog = new CastAppCatalog(new Dictionary<string, string> { ["YouTube"] = "233637DE" });
        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.OpenEnum("mediaplayer.source", rawInput));
        var wire = CastCommandTranslator.Translate(cmd, catalog);
        wire.Namespace.Should().Be(CastNamespaces.Receiver);
        var root = JsonDocument.Parse(wire.Json).RootElement;
        root.GetProperty("type").GetString().Should().Be("LAUNCH");
        root.GetProperty("appId").GetString().Should().Be("233637DE");
    }

    [Fact]
    public void Every_request_carries_the_supplied_requestId()
    {
        var volume = CastCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.volume", 30)),
            Apps, requestId: 42);
        var launch = CastCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.OpenEnum("mediaplayer.source", "YouTube")),
            Apps, requestId: 43);
        var play = CastCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Enum("mediaplayer.command", "play")),
            Apps, mediaSessionId: 7, requestId: 44);
        var seek = CastCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.position", 12)),
            Apps, mediaSessionId: 7, requestId: 45);

        RequestId(volume).Should().Be(42);
        RequestId(launch).Should().Be(43);
        RequestId(play).Should().Be(44);
        RequestId(seek).Should().Be(45);

        static int RequestId(CastWireCommand wire) =>
            JsonDocument.Parse(wire.Json).RootElement.GetProperty("requestId").GetInt32();
    }

    [Theory]
    [InlineData(0,   0.0)]
    [InlineData(100, 1.0)]
    [InlineData(150, 1.0)]
    public void Volume_clamps_at_boundaries(double inputPct, double expectedLevel)
    {
        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.volume", inputPct));
        var wire = CastCommandTranslator.Translate(cmd, Apps);
        wire.Namespace.Should().Be(CastNamespaces.Receiver);
        var root = JsonDocument.Parse(wire.Json).RootElement;
        root.GetProperty("type").GetString().Should().Be("SET_VOLUME");
        root.GetProperty("volume").GetProperty("level").GetDouble().Should().BeApproximately(expectedLevel, 1e-9);
    }
}
