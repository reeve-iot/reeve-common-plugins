using AppleTvControlLibrary.Mrp.Auth;
using AppleTvControlLibrary.Mrp.Protobuf;
using AppleTvControlLibrary.Mrp.Protocol;
using AwesomeAssertions;
using Google.Protobuf;
using Reeve.Plugins.AppleTv.Links;
using Xunit;
using PlaybackPhases = AppleTvControlLibrary.Mrp.Protobuf.PlaybackState.Types.Enum;

namespace Reeve.Plugins.AppleTv.Tests;

public sealed class NowPlayingStateTests
{
    private static readonly NowPlayingClient App = new() { BundleIdentifier = "com.apple.TVMusic", DisplayName = "Music" };

    private static ProtocolMessage Message<T>(ProtocolMessage.Types.Type type, Extension<ProtocolMessage, T> extension, T content)
    {
        var message = MrpMessages.Create(type);
        message.SetExtension(extension, content);
        return message;
    }

    private static NowPlayingState Playing(PlaybackPhases phase, Action<ContentItemMetadata>? describe = null, params CommandInfo[] commands)
    {
        var metadata = new ContentItemMetadata { Title = "Song" };
        describe?.Invoke(metadata);
        var supported = new SupportedCommands();
        supported.SupportedCommands_.AddRange(commands);
        var queue = new PlaybackQueue { Location = 0 };
        queue.ContentItems.Add(new ContentItem { Identifier = "1", Metadata = metadata });

        var state = new NowPlayingState();
        state.Handle(Message(ProtocolMessage.Types.Type.SetNowPlayingClientMessage, SetNowPlayingClientMessageExtensions.SetNowPlayingClientMessage,
            new SetNowPlayingClientMessage { Client = App }));
        state.Handle(Message(ProtocolMessage.Types.Type.SetStateMessage, SetStateMessageExtensions.SetStateMessage, new SetStateMessage
        {
            PlaybackState = phase,
            PlaybackQueue = queue,
            SupportedCommands = supported,
            PlayerPath = new PlayerPath { Client = App, Player = new NowPlayingPlayer { Identifier = "MediaRemote-DefaultPlayer" } },
        }));
        return state;
    }

    [Theory]
    [InlineData(PlaybackPhases.Playing, 1f, nameof(PlaybackPhase.Playing))]
    [InlineData(PlaybackPhases.Playing, 1.5f, nameof(PlaybackPhase.Playing))]
    [InlineData(PlaybackPhases.Paused, 0f, nameof(PlaybackPhase.Paused))]
    [InlineData(PlaybackPhases.Stopped, 0f, nameof(PlaybackPhase.Stopped))]
    [InlineData(PlaybackPhases.Interrupted, 0f, nameof(PlaybackPhase.Loading))]
    public void The_playback_state_becomes_a_phase(PlaybackPhases state, float rate, string phase)
    {
        Playing(state, m => m.PlaybackRate = rate).Read(MrpPowerState.On).Phase.ToString().Should().Be(phase);
    }

    [Theory]
    [InlineData(SendError.Types.Enum.NoError, HandlerReturnStatus.Types.Enum.Success, null)]
    [InlineData(SendError.Types.Enum.NoError, HandlerReturnStatus.Types.Enum.CommandFailed, "CommandFailed")]
    [InlineData(SendError.Types.Enum.NoError, HandlerReturnStatus.Types.Enum.SkipAdProhibited, "SkipAdProhibited")]
    [InlineData(SendError.Types.Enum.NoError, HandlerReturnStatus.Types.Enum.NoActionableNowPlayingItem, "nothing that plays takes it now")]
    [InlineData(SendError.Types.Enum.NoCommandHandlers, HandlerReturnStatus.Types.Enum.Success, "nothing that plays takes it now")]
    [InlineData(SendError.Types.Enum.NotSupported, HandlerReturnStatus.Types.Enum.Success, "NotSupported")]
    public void Both_the_sending_and_the_handling_of_a_command_can_fail(
        SendError.Types.Enum sending, HandlerReturnStatus.Types.Enum handling, string? refusal)
    {
        NowPlayingState.RefusalOf(new SendCommandResultMessage { SendError = sending, HandlerReturnStatus = handling }).Should().Be(refusal);
    }

    [Theory]
    [InlineData("tv", true)]
    [InlineData("speaker", false)]
    public void Only_the_volume_of_the_own_output_counts_as_reported(string output, bool counts)
    {
        var state = new NowPlayingState();
        state.Handle(Message(ProtocolMessage.Types.Type.DeviceInfoMessage, DeviceInfoMessageExtensions.DeviceInfoMessage,
            new DeviceInfoMessage { DeviceUID = "tv" })).Should().BeFalse();

        state.Handle(Message(ProtocolMessage.Types.Type.VolumeDidChangeMessage, VolumeDidChangeMessageExtensions.VolumeDidChangeMessage,
            new VolumeDidChangeMessage { OutputDeviceUID = output, Volume = 0.35f })).Should().Be(counts);

        state.HasVolume(35).Should().Be(counts);
        state.HasVolume(36).Should().BeFalse();
    }

    [Fact]
    public void A_paused_song_is_described_and_its_position_stays_within_its_length()
    {
        var state = Playing(PlaybackPhases.Paused, m =>
        {
            m.TrackArtistName = "Artist";
            m.AlbumName = "Album";
            m.Duration = 100;
            m.ElapsedTime = 120;
            m.ElapsedTimeTimestamp = 1;
        });

        state.Read(MrpPowerState.Off).Should().BeEquivalentTo(new
        {
            PoweredOn = false, AppId = "com.apple.TVMusic", AppName = "Music", Title = "Song", Artist = "Artist", Album = "Album",
            Position = 100, Duration = 100, Season = (int?)null, Series = (string?)null,
        });
    }

    [Theory]
    [InlineData(RepeatMode.Types.Enum.One, "track")]
    [InlineData(RepeatMode.Types.Enum.All, "all")]
    [InlineData(RepeatMode.Types.Enum.Off, "off")]
    public void Shuffle_and_repeat_are_read_only_from_enabled_commands(RepeatMode.Types.Enum mode, string repeat)
    {
        CommandInfo[] Commands(bool enabled) =>
        [
            new() { Command = Command.ChangeRepeatMode, Enabled = enabled, RepeatMode = mode },
            new() { Command = Command.ChangeShuffleMode, Enabled = enabled, ShuffleMode = ShuffleMode.Types.Enum.Songs },
        ];

        var enabled = Playing(PlaybackPhases.Paused, null, Commands(true)).Read(MrpPowerState.Unknown);
        var disabled = Playing(PlaybackPhases.Paused, null, Commands(false)).Read(MrpPowerState.Unknown);

        (enabled.Shuffle, enabled.Repeat, enabled.PoweredOn).Should().Be((true, repeat, null));
        (disabled.Shuffle, disabled.Repeat).Should().Be((null, null));
    }

    [Fact]
    public void A_skip_uses_the_interval_the_app_prefers()
    {
        var preferred = new CommandInfo { Command = Command.SkipForward, Enabled = true };
        preferred.PreferredIntervals.Add(30);
        var state = Playing(PlaybackPhases.Playing, null, preferred);

        state.SkipSeconds(Command.SkipForward).Should().Be(30);
        state.SkipSeconds(Command.SkipBackward).Should().Be(15);
    }

    [Fact]
    public void Volume_is_taken_from_the_own_output_only_while_it_is_absolute()
    {
        var state = new NowPlayingState();
        state.Handle(Message(ProtocolMessage.Types.Type.DeviceInfoMessage, DeviceInfoMessageExtensions.DeviceInfoMessage,
            new DeviceInfoMessage { DeviceUID = "own", Name = "TV" }));
        void Report(string device, float volume) => state.Handle(Message(
            ProtocolMessage.Types.Type.VolumeDidChangeMessage, VolumeDidChangeMessageExtensions.VolumeDidChangeMessage,
            new VolumeDidChangeMessage { OutputDeviceUID = device, Volume = volume }));
        Report("own", 0.5f);
        var before = state.Read(MrpPowerState.On).Volume;

        state.Handle(Message(ProtocolMessage.Types.Type.VolumeControlAvailabilityMessage,
            VolumeControlAvailabilityMessageExtensions.VolumeControlAvailabilityMessage,
            new VolumeControlAvailabilityMessage { VolumeControlAvailable = true, VolumeCapabilities = VolumeCapabilities.Types.Enum.Both }));
        Report("other", 0.9f);

        before.Should().BeNull();
        state.Read(MrpPowerState.On).Volume.Should().Be(50);
    }
}
