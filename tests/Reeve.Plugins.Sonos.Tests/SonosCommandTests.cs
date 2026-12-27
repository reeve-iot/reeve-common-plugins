using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Xunit;

namespace Reeve.Plugins.Sonos.Tests;

public sealed class SonosCommandTests
{
    private const string LivingRoom = "RINCON_A";
    private const string Kitchen = "RINCON_B";

    private static DeviceCommand Command(string token) =>
        DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Enum("mediaplayer.command", token));

    private static DeviceCommand Source(string name) =>
        DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.OpenEnum("mediaplayer.source", name));

    private static (FakeRoom Coordinator, FakeRoom Member) Grouped(FakeHousehold household, string coordinatorModel = "Sonos Arc")
    {
        var coordinator = household.Add(LivingRoom, "Living Room", coordinatorModel);
        coordinator.TransportState = "PLAYING";
        coordinator.TrackUri = "x-sonos-http:track.mp3";
        coordinator.Title = "So What";
        coordinator.Duration = "0:09:22";
        var member = household.Add(Kitchen, "Kitchen");
        household.Group(coordinator, member);
        return (coordinator, member);
    }

    [Theory]
    [InlineData(MediaPlayerCommandTokens.Play, "Play")]
    [InlineData(MediaPlayerCommandTokens.Pause, "Pause")]
    [InlineData(MediaPlayerCommandTokens.Stop, "Stop")]
    [InlineData(MediaPlayerCommandTokens.Next, "Next")]
    [InlineData(MediaPlayerCommandTokens.Previous, "Previous")]
    public async Task A_transport_command_to_a_group_member_goes_to_the_coordinator(string token, string action)
    {
        await using var test = new SonosTestHost();
        var (coordinator, member) = Grouped(test.Household);

        await test.Speaker(member).SendTypedCommandAsync(Command(token), default);

        test.Household.Commands.Should().ContainSingle().Which.Should().Match<ReceivedAction>(a =>
            a.Uid == coordinator.Uid && a.Action == action && a.Args["InstanceID"] == "0");
    }

    [Fact]
    public async Task A_command_publishes_the_new_state_without_waiting_for_the_next_poll()
    {
        await using var test = new SonosTestHost();
        var (coordinator, _) = Grouped(test.Household);

        await test.Speaker(coordinator).SendTypedCommandAsync(Command(MediaPlayerCommandTokens.Pause), default);

        test.StateOf(coordinator).State.Should().Be(MediaPlayerStateTokens.Paused);
    }

    [Fact]
    public async Task Volume_and_mute_go_to_the_speaker_itself()
    {
        await using var test = new SonosTestHost();
        var (_, member) = Grouped(test.Household);
        var command = new DeviceCommand(DeviceType.MediaPlayer,
        [
            DeviceCommandValue.Number("mediaplayer.volume", 33.6),
            DeviceCommandValue.Toggle("mediaplayer.isMuted", true),
        ]);

        await test.Speaker(member).SendTypedCommandAsync(command, default);

        test.Household.Commands.Should().OnlyContain(a => a.Uid == member.Uid);
        test.Household.Commands.Single(a => a.Action == "SetVolume").Args.Should()
            .Contain("DesiredVolume", "34").And.Contain("Channel", "Master");
        test.Household.Commands.Single(a => a.Action == "SetMute").Args.Should().Contain("DesiredMute", "1");
        test.StateOf(member).Volume.Should().Be(34);
        test.StateOf(member).IsMuted.Should().BeTrue();
    }

    [Fact]
    public async Task A_seek_is_sent_to_the_coordinator_as_a_relative_time()
    {
        await using var test = new SonosTestHost();
        var (coordinator, member) = Grouped(test.Household);

        await test.Speaker(member).SendTypedCommandAsync(
            DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.position", 3725)), default);

        test.Household.Commands.Should().ContainSingle().Which.Should().Match<ReceivedAction>(a =>
            a.Uid == coordinator.Uid && a.Action == "Seek" && a.Args["Unit"] == "REL_TIME" && a.Args["Target"] == "1:02:05");
    }

    [Theory]
    [InlineData(MediaPlayerCommandTokens.Play, "Play", "PLAYING")]
    [InlineData(MediaPlayerCommandTokens.Play, "Play", "TRANSITIONING")]
    [InlineData(MediaPlayerCommandTokens.Pause, "Pause", "PAUSED_PLAYBACK")]
    [InlineData(MediaPlayerCommandTokens.Pause, "Pause", "STOPPED")]
    [InlineData(MediaPlayerCommandTokens.Stop, "Stop", "STOPPED")]
    public async Task A_refused_command_succeeds_when_the_speaker_is_already_there(string token, string action, string state)
    {
        await using var test = new SonosTestHost();
        var (coordinator, member) = Grouped(test.Household);
        coordinator.TransportState = state;
        test.Household.UpnpErrors[action] = "701";

        var send = () => test.Speaker(member).SendTypedCommandAsync(Command(token), default);

        await send.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData(MediaPlayerCommandTokens.Play, "Play", "STOPPED", "refused to play")]
    [InlineData(MediaPlayerCommandTokens.Pause, "Pause", "PLAYING", "refused to pause")]
    [InlineData(MediaPlayerCommandTokens.Stop, "Stop", "PAUSED_PLAYBACK", "refused to stop")]
    [InlineData(MediaPlayerCommandTokens.Next, "Next", "PLAYING", "refused to skip to the next track")]
    [InlineData(MediaPlayerCommandTokens.Previous, "Previous", "PLAYING", "refused to go back to the previous track")]
    public async Task A_refused_command_that_did_not_happen_fails_and_says_why(string token, string action, string state, string expected)
    {
        await using var test = new SonosTestHost();
        var (coordinator, member) = Grouped(test.Household);
        coordinator.TransportState = state;
        test.Household.UpnpErrors[action] = "711";

        var send = () => test.Speaker(member).SendTypedCommandAsync(Command(token), default);

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("'Kitchen'").And.Contain(expected).And.Contain("711");
    }

    [Fact]
    public async Task A_refused_seek_fails_and_names_the_position()
    {
        await using var test = new SonosTestHost();
        var (coordinator, _) = Grouped(test.Household);
        test.Household.UpnpErrors["Seek"] = "711";

        var send = () => test.Speaker(coordinator).SendTypedCommandAsync(
            DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.position", 3725)), default);

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("refused to seek to 1:02:05").And.Contain("past the end of the track").And.Contain("does not allow seeking");
    }

    [Theory]
    [InlineData("Next", "711", "refused to skip to the next track")]
    [InlineData("SetMute", "800", "UPnP error 800")]
    public async Task A_refusal_after_earlier_steps_says_how_far_the_command_got(string action, string code, string expected)
    {
        await using var test = new SonosTestHost();
        var (coordinator, _) = Grouped(test.Household);
        test.Household.UpnpErrors[action] = code;
        var command = new DeviceCommand(DeviceType.MediaPlayer,
        [
            DeviceCommandValue.Number("mediaplayer.volume", 10),
            action == "Next"
                ? DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Next)
                : DeviceCommandValue.Toggle("mediaplayer.isMuted", true),
        ]);

        var send = () => test.Speaker(coordinator).SendTypedCommandAsync(command, default);

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("stopped after 1 of 2 steps").And.Contain(expected);
    }

    [Fact]
    public async Task A_refused_command_whose_state_cannot_be_read_fails_and_says_so()
    {
        await using var test = new SonosTestHost();
        var (coordinator, _) = Grouped(test.Household);
        test.Household.UpnpErrors["Pause"] = "701";
        test.Household.UpnpErrors["GetTransportInfo"] = "800";

        var send = () => test.Speaker(coordinator).SendTypedCommandAsync(Command(MediaPlayerCommandTokens.Pause), default);

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("refused Pause").And.Contain("could not be read").And.Contain("UPnP error 800");
    }

    [Fact]
    public async Task Any_other_refusal_of_a_command_fails_it()
    {
        await using var test = new SonosTestHost();
        var (coordinator, _) = Grouped(test.Household);
        test.Household.UpnpErrors["Pause"] = "800";
        test.Household.UpnpErrors["SetVolume"] = "701";

        var pause = () => test.Speaker(coordinator).SendTypedCommandAsync(Command(MediaPlayerCommandTokens.Pause), default);
        var volume = () => test.Speaker(coordinator).SendTypedCommandAsync(
            DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.volume", 10)), default);

        (await pause.Should().ThrowAsync<SonosUpnpException>()).Which.ErrorCode.Should().Be("800");
        await volume.Should().ThrowAsync<SonosUpnpException>("volume has no state that would excuse a refusal");
    }

    [Fact]
    public async Task Selecting_TV_switches_the_coordinator_to_its_own_TV_input()
    {
        await using var test = new SonosTestHost();
        var (coordinator, member) = Grouped(test.Household, "Sonos Arc");

        await test.Speaker(member).SendTypedCommandAsync(Source("TV"), default);

        test.Household.Commands.Should().ContainSingle().Which.Should().Match<ReceivedAction>(a =>
            a.Uid == coordinator.Uid && a.Action == "SetAVTransportURI"
            && a.Args["CurrentURI"] == "x-sonos-htastream:RINCON_A:spdif" && a.Args["CurrentURIMetaData"] == "");
    }

    [Fact]
    public async Task Selecting_line_in_switches_the_coordinator_to_its_own_line_in()
    {
        await using var test = new SonosTestHost();
        var (coordinator, _) = Grouped(test.Household, "Sonos Port");

        await test.Speaker(coordinator).SendTypedCommandAsync(Source("Line-in"), default);

        test.Household.Commands.Should().ContainSingle().Which.Args["CurrentURI"].Should().Be("x-rincon-stream:RINCON_A");
    }

    [Fact]
    public async Task An_input_the_model_does_not_have_is_refused_before_anything_is_sent()
    {
        await using var test = new SonosTestHost();
        var (coordinator, _) = Grouped(test.Household, "Sonos One");
        var command = new DeviceCommand(DeviceType.MediaPlayer,
        [
            DeviceCommandValue.Number("mediaplayer.volume", 50),
            DeviceCommandValue.OpenEnum("mediaplayer.source", "TV"),
        ]);

        var send = () => test.Speaker(coordinator).SendTypedCommandAsync(command, default);

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("'TV'");
        test.Household.Commands.Should().BeEmpty("a refused command is never half applied");
    }

    [Fact]
    public async Task A_radio_favourite_is_set_with_its_metadata_and_played()
    {
        await using var test = new SonosTestHost();
        var (coordinator, member) = Grouped(test.Household);
        var favorite = new FakeFavorite("Radio Paradise", "x-sonosapi-stream:s13606?sid=254", "object.item.audioItem.audioBroadcast");
        test.Household.Favorites.Add(favorite);

        await test.Speaker(member).SendTypedCommandAsync(Source("Radio Paradise"), default);

        test.Household.Commands.Select(a => (a.Uid, a.Action)).Should().Equal(
            (coordinator.Uid, "SetAVTransportURI"), (coordinator.Uid, "Play"));
        var set = test.Household.Commands.First();
        set.Args["CurrentURI"].Should().Be(favorite.Uri);
        set.Args["CurrentURIMetaData"].Should().Be(FakeHousehold.MetadataOf(favorite));
    }

    [Fact]
    public async Task An_audio_book_favourite_is_played_directly_too()
    {
        await using var test = new SonosTestHost();
        var (coordinator, _) = Grouped(test.Household);
        test.Household.Favorites.Add(new("The Hobbit", "x-rincon-cpcontainer:book", "object.item.audioItem.audioBook"));

        await test.Speaker(coordinator).SendTypedCommandAsync(Source("The Hobbit"), default);

        test.Household.Commands.Select(a => a.Action).Should().Equal("SetAVTransportURI", "Play");
    }

    [Fact]
    public async Task Any_other_favourite_replaces_the_queue_and_plays_it_from_the_first_track()
    {
        await using var test = new SonosTestHost();
        var (coordinator, _) = Grouped(test.Household);
        var favorite = new FakeFavorite("Evening Jazz", "x-rincon-cpcontainer:1006206cplaylist", "object.container.playlistContainer");
        test.Household.Favorites.Add(favorite);

        await test.Speaker(coordinator).SendTypedCommandAsync(Source("Evening Jazz"), default);

        var commands = test.Household.Commands.ToList();
        commands.Select(a => a.Action).Should().Equal("RemoveAllTracksFromQueue", "AddURIToQueue", "SetAVTransportURI", "Seek", "Play");
        commands[1].Args.Should().Contain("EnqueuedURI", favorite.Uri)
            .And.Contain("EnqueuedURIMetaData", FakeHousehold.MetadataOf(favorite))
            .And.Contain("DesiredFirstTrackNumberEnqueued", "0").And.Contain("EnqueueAsNext", "0");
        commands[2].Args["CurrentURI"].Should().Be("x-rincon-queue:RINCON_A#0");
        commands[3].Args.Should().Contain("Unit", "TRACK_NR").And.Contain("Target", "1");
    }

    [Fact]
    public async Task A_favourite_added_since_the_last_poll_can_be_selected()
    {
        await using var test = new SonosTestHost();
        var (coordinator, _) = Grouped(test.Household);
        var speaker = test.Speaker(coordinator);
        await speaker.PollOnceAsync(forceFavorites: false, default);
        test.Household.Favorites.Add(new("Radio Paradise", "x-sonosapi-stream:s13606", "object.item.audioItem.audioBroadcast"));

        await speaker.SendTypedCommandAsync(Source("Radio Paradise"), default);

        test.Household.Commands.Select(a => a.Action).Should().Equal("SetAVTransportURI", "Play");
    }

    [Fact]
    public async Task Two_favourites_with_one_name_are_refused_with_what_to_do()
    {
        await using var test = new SonosTestHost();
        var (coordinator, _) = Grouped(test.Household);
        test.Household.Favorites.Add(new("Jazz", "x-sonosapi-stream:1", "object.item.audioItem.audioBroadcast"));
        test.Household.Favorites.Add(new("Jazz", "x-sonosapi-stream:2", "object.item.audioItem.audioBroadcast"));

        var send = () => test.Speaker(coordinator).SendTypedCommandAsync(Source("Jazz"), default);

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Rename one");
        test.Household.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task A_command_with_no_media_player_value_is_refused()
    {
        await using var test = new SonosTestHost();
        var (coordinator, _) = Grouped(test.Household);

        var send = () => test.Speaker(coordinator).SendTypedCommandAsync(
            DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Text("mediaplayer.mediaTitle", "x")), default);

        await send.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Queueing_a_favourite_may_take_longer_than_an_ordinary_request()
    {
        await using var test = new SonosTestHost();
        var (coordinator, _) = Grouped(test.Household);
        test.Household.Favorites.Add(new("Evening Jazz", "x-rincon-cpcontainer:1", "object.container.playlistContainer"));
        var queued = test.Household.Held["AddURIToQueue"] = new TaskCompletionSource();
        var send = test.Speaker(coordinator).SendTypedCommandAsync(Source("Evening Jazz"), default);
        await test.Household.WhenReceivedAsync("AddURIToQueue");

        test.Clock.Advance(SonosSoapClient.RequestTimeout + TimeSpan.FromSeconds(1));
        queued.SetResult();
        await send;

        test.Household.Commands.Last().Action.Should().Be("Play");
    }

    [Fact]
    public async Task A_command_the_speaker_does_not_answer_in_time_fails_as_a_timeout_that_may_have_run()
    {
        await using var test = new SonosTestHost();
        var (coordinator, _) = Grouped(test.Household);
        test.Household.Held["Pause"] = new TaskCompletionSource();
        var send = test.Speaker(coordinator).SendTypedCommandAsync(Command(MediaPlayerCommandTokens.Pause), default);
        await test.Household.WhenReceivedAsync("Pause");

        test.Clock.Advance(SonosSoapClient.RequestTimeout);

        var failure = () => send;
        (await failure.Should().ThrowAsync<TimeoutException>()).Which.Message.Should().Contain("Pause").And.Contain("may still carry it out");
    }

    [Fact]
    public async Task A_command_stops_when_the_address_changes_hands_between_its_steps()
    {
        await using var test = new SonosTestHost();
        var (coordinator, member) = Grouped(test.Household);
        test.Household.Favorites.Add(new("Evening Jazz", "x-rincon-cpcontainer:1", "object.container.playlistContainer"));
        var queued = test.Household.Held["AddURIToQueue"] = new TaskCompletionSource();
        var send = test.Speaker(coordinator).SendTypedCommandAsync(Source("Evening Jazz"), default);
        await test.Household.WhenReceivedAsync("AddURIToQueue");

        (coordinator.Host, member.Host) = (member.Host, coordinator.Host);
        queued.SetResult();

        var failure = () => send;
        (await failure.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("stopped after 2 of 5 steps");
        test.Household.Commands.Should().OnlyContain(a => a.Uid == coordinator.Uid);
    }
}
