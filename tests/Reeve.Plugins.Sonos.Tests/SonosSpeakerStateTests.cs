using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.Sonos.Tests;

public sealed class SonosSpeakerStateTests
{
    private const string LivingRoom = "RINCON_A";
    private const string Kitchen = "RINCON_B";

    private static FakeRoom PlayingTrack(FakeHousehold household, string uid = LivingRoom, string name = "Living Room")
    {
        var room = household.Add(uid, name);
        room.TransportState = "PLAYING";
        room.TrackUri = "x-sonos-http:track%3a1.mp3?sid=2";
        room.Title = "Blue in Green";
        room.Artist = "Miles Davis";
        room.Album = "Kind of Blue";
        room.Duration = "0:05:37";
        room.Position = "0:01:15";
        room.Track = 2;
        room.PlayMode = "SHUFFLE_NOREPEAT";
        return room;
    }

    [Fact]
    public async Task A_playing_track_is_reported_with_its_metadata_position_and_volume()
    {
        await using var test = new SonosTestHost();
        var room = PlayingTrack(test.Household);
        room.Volume = 22;

        var state = await test.PollAsync(room);

        state.State.Should().Be(MediaPlayerStateTokens.Playing);
        state.FriendlyName.Should().Be("Living Room");
        state.Volume.Should().Be(22);
        state.IsMuted.Should().BeFalse();
        state.MediaTitle.Should().Be("Blue in Green");
        state.MediaArtist.Should().Be("Miles Davis");
        state.Position.Should().Be(75);
        state.Duration.Should().Be(337);
        state.Source.Should().BeNull("a queue track is not one of the named Sonos sources");
        state.Vendor("sonos.album").Should().Be("Kind of Blue");
        state.Vendor("sonos.queuePosition").Should().Be("2");
        state.Vendor("sonos.shuffle").Should().Be("true");
        state.Vendor("sonos.repeat").Should().Be("off");
    }

    [Theory]
    [InlineData("PAUSED_PLAYBACK", MediaPlayerStateTokens.Paused)]
    [InlineData("STOPPED", MediaPlayerStateTokens.Paused)]
    [InlineData("TRANSITIONING", MediaPlayerStateTokens.Buffering)]
    [InlineData("SOMETHING_NEW", MediaPlayerStateTokens.Idle)]
    public async Task A_loaded_track_maps_the_transport_state(string transport, string expected)
    {
        await using var test = new SonosTestHost();
        var room = PlayingTrack(test.Household);
        room.TransportState = transport;

        (await test.PollAsync(room)).State.Should().Be(expected);
    }

    [Theory]
    [InlineData("PAUSED_PLAYBACK")]
    [InlineData("STOPPED")]
    public async Task A_speaker_without_media_is_idle_and_reports_no_track(string transport)
    {
        await using var test = new SonosTestHost();
        var room = test.Household.Add(LivingRoom, "Living Room");
        room.TransportState = transport;

        var state = await test.PollAsync(room);

        state.State.Should().Be(MediaPlayerStateTokens.Idle);
        state.MediaTitle.Should().BeNull();
        state.Position.Should().BeNull("an absent position is not zero");
        state.Duration.Should().BeNull();
    }

    [Theory]
    [InlineData("x-rincon-stream:RINCON_A", "Line-in")]
    [InlineData("x-sonos-htastream:RINCON_A:spdif", "TV")]
    public async Task An_input_is_the_source_and_the_title_and_has_no_position(string uri, string source)
    {
        await using var test = new SonosTestHost();
        var room = test.Household.Add(LivingRoom, "Living Room");
        room.TransportState = "PLAYING";
        room.TrackUri = uri;
        room.Duration = "NOT_IMPLEMENTED";
        room.Position = "NOT_IMPLEMENTED";

        var state = await test.PollAsync(room);

        state.State.Should().Be(MediaPlayerStateTokens.Playing);
        state.Source.Should().Be(source);
        state.MediaTitle.Should().Be(source);
        state.Position.Should().BeNull();
    }

    [Theory]
    [InlineData("x-sonos-vli:RINCON_A:1,airplay:abc", "AirPlay")]
    [InlineData("x-sonos-vli:RINCON_A:2,spotify:abc", "Spotify Connect")]
    public async Task A_streaming_session_names_its_source_and_keeps_the_track(string uri, string source)
    {
        await using var test = new SonosTestHost();
        var room = PlayingTrack(test.Household);
        room.TrackUri = uri;

        var state = await test.PollAsync(room);

        state.Source.Should().Be(source);
        state.MediaTitle.Should().Be("Blue in Green");
    }

    [Theory]
    [InlineData("Radiohead - Weird Fishes", "Weird Fishes", "Radiohead")]
    [InlineData("BR P|TYPE=SNG|TITLE Couleurs|ARTIST M83|ALBUM Saturdays = Youth", "Couleurs", "M83")]
    public async Task A_radio_stream_takes_title_and_artist_from_the_stream_content(string content, string title, string artist)
    {
        await using var test = new SonosTestHost();
        var room = test.Household.Add(LivingRoom, "Living Room");
        room.TransportState = "PLAYING";
        room.TrackUri = "x-sonosapi-stream:s13606?sid=254";
        room.Title = "x-sonosapi-stream:s13606?sid=254";
        room.StreamContent = content;
        room.Position = "0:02:41";

        var state = await test.PollAsync(room);

        state.MediaTitle.Should().Be(title);
        state.MediaArtist.Should().Be(artist);
        state.Position.Should().Be(161);
        state.Duration.Should().BeNull("a stream has no length");
    }

    [Fact]
    public async Task A_radio_stream_without_content_does_not_show_its_address_as_the_title()
    {
        await using var test = new SonosTestHost();
        var room = test.Household.Add(LivingRoom, "Living Room");
        room.TransportState = "PLAYING";
        room.TrackUri = "x-sonosapi-stream:s13606?sid=254";
        room.Title = "x-sonosapi-stream:s13606?sid=254";
        room.StreamContent = "";

        var state = await test.PollAsync(room);

        state.MediaTitle.Should().BeNull();
        state.State.Should().Be(MediaPlayerStateTokens.Playing);
    }

    [Fact]
    public async Task A_group_member_reports_the_coordinators_media_and_its_own_volume()
    {
        await using var test = new SonosTestHost();
        var coordinator = PlayingTrack(test.Household);
        var member = test.Household.Add(Kitchen, "Kitchen");
        member.TrackUri = "x-rincon:" + LivingRoom;
        member.Volume = 15;
        member.Mute = true;
        test.Household.Group(coordinator, member);

        var state = await test.PollAsync(member);

        state.State.Should().Be(MediaPlayerStateTokens.Playing);
        state.MediaTitle.Should().Be("Blue in Green");
        state.Volume.Should().Be(15);
        state.IsMuted.Should().BeTrue();
        state.Vendor("sonos.groupCoordinator").Should().Be("Living Room");
        state.Vendor("sonos.groupMembers").Should().Be("""["Living Room","Kitchen"]""");
    }

    [Fact]
    public async Task A_bonded_invisible_speaker_is_left_out_of_the_group_members()
    {
        await using var test = new SonosTestHost();
        var coordinator = PlayingTrack(test.Household);
        var sub = test.Household.Add("RINCON_SUB", "Living Room", "Sonos Sub");
        sub.Invisible = true;
        test.Household.Group(coordinator, sub);

        var state = await test.PollAsync(coordinator);

        state.Vendor("sonos.groupMembers").Should().Be("""["Living Room"]""");
    }

    [Fact]
    public async Task A_battery_speaker_reports_level_power_source_and_charging()
    {
        await using var test = new SonosTestHost();
        var room = test.Household.Add(LivingRoom, "Patio", "Sonos Move 2");
        room.Battery = (76, "SONOS_CHARGING_RING");

        var state = await test.PollAsync(room);

        state.Vendor("sonos.batteryLevel").Should().Be("76");
        state.Vendor("sonos.powerSource").Should().Be("SONOS_CHARGING_RING");
        state.Vendor("sonos.charging").Should().Be("true");
    }

    [Fact]
    public async Task A_speaker_without_a_battery_reports_no_battery_properties()
    {
        await using var test = new SonosTestHost();
        var room = test.Household.Add(LivingRoom, "Living Room");

        var state = await test.PollAsync(room);

        state.UnmappedProperties!.Select(p => p.Key).Should().NotContain(k => k.Contains("battery") || k.Contains("charging"));
    }

    [Fact]
    public async Task The_battery_is_read_again_only_after_its_interval()
    {
        await using var test = new SonosTestHost();
        var room = test.Household.Add(LivingRoom, "Patio", "Sonos Move 2");
        room.Battery = (76, "BATTERY");
        var speaker = test.Speaker(room);
        await speaker.PollOnceAsync(forceFavorites: false, default);

        room.Battery = (70, "BATTERY");
        await speaker.PollOnceAsync(forceFavorites: false, default);
        test.StateOf(room).Vendor("sonos.batteryLevel").Should().Be("76");

        test.Clock.Advance(SonosSpeaker.BatteryInterval);
        await speaker.PollOnceAsync(forceFavorites: false, default);
        test.StateOf(room).Vendor("sonos.batteryLevel").Should().Be("70");
        test.StateOf(room).Vendor("sonos.charging").Should().Be("false");
    }

    [Theory]
    [InlineData("Sonos Arc", new[] { "TV", "Radio Paradise" })]
    [InlineData("Sonos Port", new[] { "Line-in", "Radio Paradise" })]
    [InlineData("Sonos Amp", new[] { "Line-in", "TV", "Radio Paradise" })]
    [InlineData("Sonos One", new[] { "Radio Paradise" })]
    public async Task The_sources_are_the_inputs_of_the_model_followed_by_the_favourites(string model, string[] expected)
    {
        await using var test = new SonosTestHost();
        var room = test.Household.Add(LivingRoom, "Living Room", model);
        test.Household.Favorites.Add(new("Radio Paradise", "x-sonosapi-stream:s13606", "object.item.audioItem.audioBroadcast"));

        await test.PollAsync(room);

        var source = test.Host.DeviceEventSink.CapabilityChanges.Last().Descriptor.Capabilities.Single(c => c.Key == "mediaplayer.source");
        source.AllowedTokens.Should().Equal(expected);
        source.Controllable.Should().BeTrue();
        var discovered = test.Host.DeviceEventSink.Discovered.OfType<DiscoveredMediaPlayerDevice>().Single();
        discovered.FriendlyName.Should().Be("Living Room");
        discovered.Source!.AllowedValues.Should().Equal(expected);
    }

    [Fact]
    public async Task A_speaker_with_no_input_and_no_favourite_cannot_be_given_a_source()
    {
        await using var test = new SonosTestHost();
        var room = test.Household.Add(LivingRoom, "Living Room");

        await test.PollAsync(room);

        test.Host.DeviceEventSink.CapabilityChanges.Last().Descriptor.Capabilities
            .Single(c => c.Key == "mediaplayer.source").Controllable.Should().BeFalse();
    }

    [Fact]
    public async Task The_capabilities_are_published_again_when_the_favourites_change()
    {
        await using var test = new SonosTestHost();
        var room = test.Household.Add(LivingRoom, "Living Room");
        var speaker = test.Speaker(room);
        await speaker.PollOnceAsync(forceFavorites: false, default);
        await speaker.PollOnceAsync(forceFavorites: false, default);
        test.Host.DeviceEventSink.CapabilityChanges.Should().HaveCount(1, "an unchanged source list is not published again");

        test.Household.Favorites.Add(new("Evening Jazz", "x-rincon-cpcontainer:1", "object.container.playlistContainer"));
        test.Clock.Advance(SonosSpeaker.FavoritesInterval);
        await speaker.PollOnceAsync(forceFavorites: false, default);

        test.Host.DeviceEventSink.CapabilityChanges.Should().HaveCount(2);
        test.Host.DeviceEventSink.CapabilityChanges.Last().Descriptor.Capabilities
            .Single(c => c.Key == "mediaplayer.source").AllowedTokens.Should().Equal("Evening Jazz");
    }

    [Fact]
    public async Task An_unreachable_speaker_goes_offline_and_comes_back()
    {
        await using var test = new SonosTestHost();
        var room = PlayingTrack(test.Household);
        var speaker = test.Speaker(room);
        await speaker.PollOnceAsync(forceFavorites: false, default);
        speaker.Online.Should().BeTrue();

        room.Unreachable = true;
        await speaker.PollOnceAsync(forceFavorites: false, default);
        speaker.Online.Should().BeFalse();
        test.Host.DeviceEventSink.AvailabilityChanges.Last().Online.Should().BeFalse();

        room.Unreachable = false;
        await speaker.PollOnceAsync(forceFavorites: false, default);
        speaker.Online.Should().BeTrue();
        test.Host.DeviceEventSink.AvailabilityChanges.Last().Online.Should().BeTrue();
    }

    [Fact]
    public async Task A_member_whose_coordinator_is_unreachable_goes_offline()
    {
        await using var test = new SonosTestHost();
        var coordinator = PlayingTrack(test.Household);
        var member = test.Household.Add(Kitchen, "Kitchen");
        test.Household.Group(coordinator, member);
        var speaker = test.Speaker(member);
        await speaker.PollOnceAsync(forceFavorites: false, default);

        coordinator.Unreachable = true;
        await speaker.PollOnceAsync(forceFavorites: false, default);

        speaker.Online.Should().BeFalse("the playback state of the group cannot be read");
    }

    [Fact]
    public async Task A_speaker_that_became_a_bonded_satellite_goes_offline()
    {
        await using var test = new SonosTestHost();
        var room = PlayingTrack(test.Household);
        var speaker = test.Speaker(room);
        await speaker.PollOnceAsync(forceFavorites: false, default);

        room.Invisible = true;
        await speaker.PollOnceAsync(forceFavorites: false, default);

        speaker.Online.Should().BeFalse();
    }

    [Fact]
    public async Task A_running_speaker_polls_again_each_time_the_interval_elapses()
    {
        await using var test = new SonosTestHost();
        var room = PlayingTrack(test.Household);
        var speaker = test.Speaker(room);
        var interval = TimeSpan.FromSeconds(60);

        _ = speaker.StartAsync(interval, default);
        await test.Clock.WhenArmedAtAsync(test.Clock.GetUtcNow() + interval);
        test.StateOf(room).State.Should().Be(MediaPlayerStateTokens.Playing);

        room.TransportState = "PAUSED_PLAYBACK";
        test.Clock.Advance(interval);
        await test.Clock.WhenArmedAtAsync(test.Clock.GetUtcNow() + interval);

        test.Host.DeviceEventSink.CanonicalStateChanges.Should().HaveCount(2);
        test.StateOf(room).State.Should().Be(MediaPlayerStateTokens.Paused);
    }

    [Fact]
    public async Task A_speaker_that_cannot_be_read_from_the_start_is_reported_offline_once()
    {
        await using var test = new SonosTestHost();
        var room = PlayingTrack(test.Household);
        room.Unreachable = true;
        var speaker = test.Speaker(room);

        await speaker.PollOnceAsync(forceFavorites: false, default);
        await speaker.PollOnceAsync(forceFavorites: false, default);

        test.Host.DeviceEventSink.AvailabilityChanges.Should().ContainSingle().Which.Online.Should().BeFalse();
    }

    [Fact]
    public async Task A_speaker_released_while_it_is_being_read_publishes_nothing_more()
    {
        await using var test = new SonosTestHost();
        var room = PlayingTrack(test.Household);
        test.Household.Held["GetVolume"] = new TaskCompletionSource();
        var speaker = test.Speaker(room);
        var poll = speaker.PollOnceAsync(forceFavorites: false, default);
        await test.Household.WhenReceivedAsync("GetVolume");

        await speaker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        await poll;
        await speaker.PollOnceAsync(forceFavorites: false, default);

        test.Host.DeviceEventSink.AvailabilityChanges.Should().BeEmpty("another replica may be publishing the speaker already");
        test.Host.DeviceEventSink.CanonicalStateChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task A_poll_that_fails_once_the_lease_is_lost_does_not_report_the_speaker_offline()
    {
        await using var test = new SonosTestHost();
        var room = PlayingTrack(test.Household);
        var lease = new LosableLease();
        var speaker = test.Speaker(room, lease);
        await speaker.PollOnceAsync(forceFavorites: false, default);

        lease.Lose();
        room.Unreachable = true;
        await speaker.PollOnceAsync(forceFavorites: false, default);

        test.Host.DeviceEventSink.AvailabilityChanges.Select(a => a.Online).Should().Equal([true], "the new lease holder reports the speaker from now on");
    }

    [Fact]
    public async Task A_speaker_that_answers_again_once_the_lease_is_lost_is_not_reported_by_its_old_holder()
    {
        await using var test = new SonosTestHost();
        var room = PlayingTrack(test.Household);
        var lease = new LosableLease();
        var speaker = test.Speaker(room, lease);
        await speaker.PollOnceAsync(forceFavorites: false, default);
        room.Unreachable = true;
        await speaker.PollOnceAsync(forceFavorites: false, default);
        var published = test.Host.DeviceEventSink.CanonicalStateChanges.Count;

        lease.Lose();
        room.Unreachable = false;
        await speaker.PollOnceAsync(forceFavorites: false, default);

        test.Host.DeviceEventSink.AvailabilityChanges.Select(a => a.Online).Should().Equal([true, false],
            "the new lease holder has reported the speaker offline already and would not repeat it");
        test.Host.DeviceEventSink.CanonicalStateChanges.Should().HaveCount(published);
    }

    [Fact]
    public async Task The_lease_is_not_probed_while_the_availability_stays_the_same()
    {
        await using var test = new SonosTestHost();
        var room = PlayingTrack(test.Household);
        var lease = new LosableLease();
        var speaker = test.Speaker(room, lease);
        await speaker.PollOnceAsync(forceFavorites: false, default);
        var probes = lease.Probes;

        await speaker.PollOnceAsync(forceFavorites: false, default);
        await speaker.PollOnceAsync(forceFavorites: false, default);

        lease.Probes.Should().Be(probes);
    }

    [Fact]
    public async Task A_speaker_that_answers_again_counts_as_online_although_the_lease_could_not_be_probed()
    {
        await using var test = new SonosTestHost();
        var room = PlayingTrack(test.Household);
        var lease = new LosableLease();
        var speaker = test.Speaker(room, lease);
        await speaker.PollOnceAsync(forceFavorites: false, default);
        lease.Break();
        room.Unreachable = true;
        await speaker.PollOnceAsync(forceFavorites: false, default);
        speaker.Online.Should().BeFalse();

        lease.Mend();
        room.Unreachable = false;
        await speaker.PollOnceAsync(forceFavorites: false, default);

        speaker.Online.Should().BeTrue();
        speaker.Problem.Should().BeNull();
    }

    [Fact]
    public async Task A_command_that_was_carried_out_succeeds_although_the_lease_probe_hangs()
    {
        await using var test = new SonosTestHost();
        var room = PlayingTrack(test.Household);
        var lease = new LosableLease();
        lease.Hang();
        var held = new TaskCompletionSource();
        test.Household.Held["GetVolume"] = held;
        var speaker = test.Speaker(room, lease);
        var command = speaker.SendTypedCommandAsync(
            new DeviceCommand(DeviceType.MediaPlayer, [DeviceCommandValue.Number("mediaplayer.volume", 34)]), default);
        await test.Household.WhenReceivedAsync("GetVolume");

        var givenUp = test.Clock.WhenArmedAtAsync(test.Clock.GetUtcNow() + SonosSpeaker.LeaseProbeTimeout);
        held.TrySetException(new HttpRequestException("The connection was closed."));
        await givenUp;
        test.Clock.Advance(SonosSpeaker.LeaseProbeTimeout);
        await command.WaitAsync(TimeSpan.FromSeconds(30));

        test.Household.Commands.Select(a => a.Action).Should().Equal("SetVolume");
        test.Host.DeviceEventSink.AvailabilityChanges.Should().BeEmpty("the lease is not confirmed");

        lease.Mend();
        await speaker.PollOnceAsync(forceFavorites: false, default);
        test.Host.DeviceEventSink.AvailabilityChanges.Select(a => a.Online).Should().Equal([false], "the next poll reports what the last one could not");
    }

    [Fact]
    public async Task A_lease_probe_that_hangs_does_not_release_the_speaker()
    {
        await using var test = new SonosTestHost();
        var lease = new LosableLease();
        var speaker = test.Speaker(PlayingTrack(test.Household), lease);
        _ = speaker.StartAsync(TimeSpan.FromHours(1), default);
        await test.Clock.WhenArmedAtAsync(test.Clock.GetUtcNow() + speaker.FenceInterval);
        await test.Clock.WhenArmedAtAsync(test.Clock.GetUtcNow() + TimeSpan.FromHours(1));

        lease.Hang();
        test.Clock.Advance(speaker.FenceInterval);
        await test.Clock.WhenArmedAtAsync(test.Clock.GetUtcNow() + SonosSpeaker.LeaseProbeTimeout);
        test.Clock.Advance(SonosSpeaker.LeaseProbeTimeout);
        await test.Clock.WhenArmedAtAsync(test.Clock.GetUtcNow() + speaker.FenceInterval);
        test.LeaseLosses.Should().Be(0, "the lease may still be held");
    }

    [Fact]
    public async Task Nothing_is_logged_about_going_offline_once_the_lease_is_lost()
    {
        var log = new WarningLog();
        await using var test = new SonosTestHost { Logger = log };
        var room = PlayingTrack(test.Household);
        var lease = new LosableLease();
        var speaker = test.Speaker(room, lease);
        await speaker.PollOnceAsync(forceFavorites: false, default);

        lease.Lose();
        room.Unreachable = true;
        await speaker.PollOnceAsync(forceFavorites: false, default);
        await speaker.PollOnceAsync(forceFavorites: false, default);

        log.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_poll_that_fails_while_the_speaker_is_released_does_not_report_it_offline()
    {
        await using var test = new SonosTestHost();
        var room = PlayingTrack(test.Household);
        var speaker = test.Speaker(room);
        var held = new TaskCompletionSource();
        test.Household.Held["GetVolume"] = held;
        var poll = speaker.PollOnceAsync(forceFavorites: false, default);
        await test.Household.WhenReceivedAsync("GetVolume");

        var release = speaker.DisposeAsync().AsTask();
        held.TrySetException(new HttpRequestException("The connection was closed."));
        await release;
        await poll;

        test.Host.DeviceEventSink.AvailabilityChanges.Should().BeEmpty("another replica may be publishing the speaker already");
    }

    [Fact]
    public async Task A_speaker_that_does_not_answer_in_time_goes_offline()
    {
        await using var test = new SonosTestHost();
        var room = PlayingTrack(test.Household);
        test.Household.Held["GetVolume"] = new TaskCompletionSource();
        var poll = test.Speaker(room).PollOnceAsync(forceFavorites: false, default);
        await test.Household.WhenReceivedAsync("GetVolume");

        test.Clock.Advance(SonosSoapClient.RequestTimeout);
        await poll;

        test.Host.DeviceEventSink.AvailabilityChanges.Should().ContainSingle().Which.Online.Should().BeFalse();
    }

    [Fact]
    public async Task A_member_whose_coordinator_was_not_discovered_offers_no_inputs()
    {
        await using var test = new SonosTestHost();
        var coordinator = PlayingTrack(test.Household);
        var member = test.Household.Add(Kitchen, "Kitchen", "Sonos Arc");
        test.Household.Group(coordinator, member);
        test.UndiscoveredUids.Add(coordinator.Uid);

        await test.PollAsync(member);

        test.Host.DeviceEventSink.CapabilityChanges.Last().Descriptor.Capabilities
            .Single(c => c.Key == "mediaplayer.source").AllowedTokens.Should().BeNullOrEmpty("the member's own TV input is not the group's");
    }

    [Theory]
    [InlineData("http://192.0.2.80/music/So%20What.ogg", "So What", "So What")]
    [InlineData("http://192.0.2.80/music/So%20What.ogg", "192.0.2.80/music", null)]
    [InlineData("x-sonos-http:So%20What.mp3?sid=2", "So What", null)]
    public async Task A_title_that_repeats_the_address_is_dropped_unless_it_names_the_file(string uri, string title, string? expected)
    {
        await using var test = new SonosTestHost();
        var room = PlayingTrack(test.Household);
        room.TrackUri = uri;
        room.Title = title;

        (await test.PollAsync(room)).MediaTitle.Should().Be(expected);
    }

    [Fact]
    public async Task Another_speaker_answering_at_the_old_address_is_not_published_as_this_one()
    {
        await using var test = new SonosTestHost();
        var living = PlayingTrack(test.Household);
        var kitchen = test.Household.Add(Kitchen, "Kitchen");
        var speaker = test.Speaker(kitchen);
        (living.Host, kitchen.Host) = (kitchen.Host, living.Host);

        await speaker.PollOnceAsync(forceFavorites: false, default);
        await speaker.PollOnceAsync(forceFavorites: false, default);

        test.Host.DeviceEventSink.CanonicalStateChanges.Should().BeEmpty();
        test.Host.DeviceEventSink.AvailabilityChanges.Should().ContainSingle().Which.Online.Should().BeFalse();
        test.Moves.Should().ContainSingle("one move asks for one discovery").Which.Should().Be(
            new SonosMove(Kitchen, new Uri($"http://{living.Host}:1400"), new Uri($"http://{kitchen.Host}:1400")));
    }

    [Fact]
    public async Task A_satellite_that_took_over_the_address_of_a_speaker_gets_none_of_its_commands()
    {
        await using var test = new SonosTestHost();
        var living = PlayingTrack(test.Household);
        var office = test.Household.Add(Kitchen, "Office");
        var speaker = test.Speaker(office);
        var sub = test.Household.Add("RINCON_SUB", "Living Room", "Sonos Sub");
        test.Household.Bond(living, sub);
        sub.Host = office.Host;
        office.ReportedLocation = office.Location;
        office.Host = "192.0.2.99";
        office.Unreachable = true;

        var send = () => speaker.SendTypedCommandAsync(
            DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.volume", 88)), default);
        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("not sent").And.Contain("another device answers");
        await speaker.PollOnceAsync(forceFavorites: false, default);

        test.Household.Commands.Should().BeEmpty();
        test.Host.DeviceEventSink.CanonicalStateChanges.Should().BeEmpty();
        test.Host.DeviceEventSink.AvailabilityChanges.Should().ContainSingle().Which.Online.Should().BeFalse();
    }

    [Fact]
    public async Task A_coordinator_that_moved_while_the_members_view_is_outdated_is_not_mixed_up_with_who_answers_there()
    {
        await using var test = new SonosTestHost();
        var living = PlayingTrack(test.Household);
        var kitchen = test.Household.Add(Kitchen, "Kitchen");
        var office = PlayingTrack(test.Household, "RINCON_C", "Office");
        test.Household.Group(living, kitchen);
        kitchen.OutdatedView = test.Household.ZoneGroupState();
        (living.Host, office.Host) = (office.Host, living.Host);
        var speaker = test.Speaker(kitchen);

        var send = () => speaker.SendTypedCommandAsync(
            DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Pause)), default);
        await send.Should().ThrowAsync<InvalidOperationException>();
        await speaker.PollOnceAsync(forceFavorites: false, default);

        test.Household.Commands.Should().BeEmpty();
        test.Host.DeviceEventSink.CanonicalStateChanges.Should().BeEmpty();
        test.Moves.Should().ContainSingle().Which.Should().Match<SonosMove>(m => m.Uid == LivingRoom && m.To!.Host == living.Host);
    }

    [Fact]
    public async Task An_outdated_entry_at_the_same_address_does_not_block_the_speaker_that_answers_there()
    {
        await using var test = new SonosTestHost();
        var room = PlayingTrack(test.Household);
        var gone = test.Household.Add(Kitchen, "Kitchen");
        gone.Unreachable = true;
        gone.ReportedLocation = room.Location;

        (await test.PollAsync(room)).State.Should().Be(MediaPlayerStateTokens.Playing);
    }

    [Fact]
    public async Task A_group_coordinator_at_a_refused_address_is_not_contacted()
    {
        await using var test = new SonosTestHost();
        var coordinator = PlayingTrack(test.Household);
        var member = test.Household.Add(Kitchen, "Kitchen");
        test.Household.Group(coordinator, member);
        coordinator.ReportedLocation = "http://127.99.0.7:1400/xml/device_description.xml";

        await test.Speaker(member).PollOnceAsync(forceFavorites: false, default);

        test.Household.Requested.Should().OnlyContain(uri => uri.Host == member.Host);
    }
}
