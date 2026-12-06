using AwesomeAssertions;
using Reeve.Plugins.Cast;
using Xunit;

namespace Reeve.Plugins.Cast.Tests;

public sealed class CastStateMapperTests
{
    private const string Receiver = """
    {"type":"RECEIVER_STATUS","status":{"applications":[{"appId":"233637DE","displayName":"YouTube","sessionId":"s1","transportId":"web-1","statusText":"YouTube"}],"volume":{"level":0.6,"muted":false}}}
    """;

    private const string MediaStatus = """
    {"type":"MEDIA_STATUS","status":[{"mediaSessionId":7,"playerState":"PLAYING","currentTime":45.0,"media":{"duration":213.0,"contentId":"abc","metadata":{"title":"Song","artist":"Band"}}}]}
    """;

    [Fact]
    public void Maps_volume_state_mute_app_title_artist_position_duration()
    {
        var device = CastStateMapper.Map(Guid.Empty, "cast/uuid", "Living Room TV", Receiver, MediaStatus);

        device.Should().NotBeNull();
        device!.Volume.Should().Be(60, "0.6 → 60%");
        device.IsMuted.Should().BeFalse();
        device.State.Should().Be("playing", "PLAYING → playing");
        device.Source.Should().Be("YouTube", "running app displayName");
        device.MediaTitle.Should().Be("Song");
        device.MediaArtist.Should().Be("Band");
        device.Position.Should().Be(45.0);
        device.Duration.Should().Be(213.0);
    }

    [Fact]
    public void No_running_app_maps_to_standby()
    {
        const string idle = """{"type":"RECEIVER_STATUS","status":{"applications":[],"volume":{"level":0.3,"muted":false}}}""";
        var device = CastStateMapper.Map(Guid.Empty, "cast/uuid", "TV", idle, mediaStatusJson: null);
        device!.State.Should().Be("standby", "powered, no app running → standby");
        device.Volume.Should().Be(30);
    }

    [Fact]
    public void Idle_screen_backdrop_app_maps_to_standby_not_idle()
    {
        const string recv = """{"type":"RECEIVER_STATUS","status":{"applications":[{"appId":"E8C28D3C","displayName":"Backdrop","transportId":"backdrop-1","isIdleScreen":true}],"volume":{"level":0.2,"muted":false}}}""";
        var device = CastStateMapper.Map(Guid.Empty, "cast/uuid", "TV", recv, mediaStatusJson: null);
        device!.State.Should().Be("standby", "the only app is the idle-screen Backdrop → standby");
        device.Source.Should().BeNull("the Backdrop idle-screen app is not a user-facing source");
    }

    [Fact]
    public void Real_app_is_selected_even_when_an_idle_screen_app_is_also_present()
    {
        const string recv = """{"type":"RECEIVER_STATUS","status":{"applications":[{"appId":"E8C28D3C","displayName":"Backdrop","transportId":"backdrop-1","isIdleScreen":true},{"appId":"233637DE","displayName":"YouTube","transportId":"web-1"}],"volume":{"level":0.5,"muted":false}}}""";
        var device = CastStateMapper.Map(Guid.Empty, "cast/uuid", "TV", recv, mediaStatusJson: null);
        device!.Source.Should().Be("YouTube", "the non-idle-screen app is the running app");
    }

    [Fact]
    public void Default_media_receiver_with_no_media_maps_to_idle()
    {
        const string recv = """{"type":"RECEIVER_STATUS","status":{"applications":[{"appId":"CC1AD845","displayName":"Default Media Receiver","sessionId":"s","transportId":"t"}],"volume":{"level":0.5,"muted":false}}}""";
        var device = CastStateMapper.Map(Guid.Empty, "cast/uuid", "TV", recv, mediaStatusJson: null);
        device!.State.Should().Be("idle", "app running but no media → idle");
    }

    [Fact]
    public void Paused_and_muted_map_through()
    {
        const string recv = """{"type":"RECEIVER_STATUS","status":{"applications":[{"appId":"X","displayName":"YouTube","transportId":"t"}],"volume":{"level":0.1,"muted":true}}}""";
        const string media = """{"type":"MEDIA_STATUS","status":[{"playerState":"PAUSED","media":{"metadata":{"title":"T"}}}]}""";
        var device = CastStateMapper.Map(Guid.Empty, "cast/uuid", "TV", recv, media);
        device!.State.Should().Be("paused");
        device.IsMuted.Should().BeTrue();
    }

    [Fact]
    public void Unmapped_cast_fields_are_retained()
    {
        var device = CastStateMapper.Map(Guid.Empty, "cast/uuid", "TV", Receiver, MediaStatus);
        device!.UnmappedProperties.Should().Contain(p => p.Key == "contentId");
        device.UnmappedProperties.Should().Contain(p => p.Key == "transportId");
    }

    [Fact]
    public void Malformed_receiver_json_returns_null()
    {
        var result = CastStateMapper.Map(Guid.Empty, "s", "n", "{ not json", mediaStatusJson: null);
        result.Should().BeNull("unparseable receiver JSON must yield null");
    }

    [Fact]
    public void Malformed_media_status_degrades_to_receiver_only_state()
    {
        const string recv = """{"type":"RECEIVER_STATUS","status":{"applications":[{"appId":"X","displayName":"App","transportId":"t"}],"volume":{"level":0.5,"muted":false}}}""";
        var result = CastStateMapper.Map(Guid.Empty, "s", "n", recv, "{ broken");
        result.Should().NotBeNull("malformed media JSON must not throw or return null");
        result!.Volume.Should().Be(50, "receiver volume must still be mapped");
        result.State.Should().NotBeNull("state must be derived from receiver even without media");
    }

    [Fact]
    public void Artist_falls_back_to_subtitle_when_artist_absent()
    {
        const string recv = """{"type":"RECEIVER_STATUS","status":{"applications":[{"appId":"X","displayName":"App","transportId":"t"}],"volume":{"level":0.4,"muted":false}}}""";
        const string media = """{"type":"MEDIA_STATUS","status":[{"playerState":"PLAYING","media":{"metadata":{"subtitle":"My Subtitle"}}}]}""";
        var device = CastStateMapper.Map(Guid.Empty, "s", "n", recv, media);
        device!.MediaArtist.Should().Be("My Subtitle", "subtitle is the fallback when artist is absent");
    }

    [Fact]
    public void Source_falls_back_to_appId_when_displayName_absent()
    {
        const string recv = """{"type":"RECEIVER_STATUS","status":{"applications":[{"appId":"MyAppId","transportId":"t"}],"volume":{"level":0.4,"muted":false}}}""";
        var device = CastStateMapper.Map(Guid.Empty, "s", "n", recv, mediaStatusJson: null);
        device!.Source.Should().Be("MyAppId", "appId is the fallback source when displayName is absent");
    }
}
