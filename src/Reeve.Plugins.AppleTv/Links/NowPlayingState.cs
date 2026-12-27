using AppleTvControlLibrary.Mrp.PlayerState;
using AppleTvControlLibrary.Mrp.Protobuf;
using AppleTvControlLibrary.Mrp.Protocol;
using Google.Protobuf;

namespace Reeve.Plugins.AppleTv.Links;

internal sealed class NowPlayingState
{
    private const int DefaultSkipSeconds = 15;
    private const string NothingTakesIt = "nothing that plays takes it now";

    private readonly MrpPlayerStateManager players = new();
    private double? volume;

    public string? OutputDevice { get; private set; }

    public bool Handle(ProtocolMessage message)
    {
        players.MessageReceived(message);
        return ReadDevice(message);
    }

    public bool HasVolume(double percent) => volume is { } known && Math.Abs(known - percent) < 0.05;

    public static string? RefusalOf(SendCommandResultMessage? result) => result switch
    {
        null or { SendError: SendError.Types.Enum.NoError, HandlerReturnStatus: HandlerReturnStatus.Types.Enum.Success } => null,
        { SendError: SendError.Types.Enum.NoCommandHandlers } => NothingTakesIt,
        { SendError: not SendError.Types.Enum.NoError } => $"{result.SendError}",
        { HandlerReturnStatus: HandlerReturnStatus.Types.Enum.NoActionableNowPlayingItem } => NothingTakesIt,
        _ => $"{result.HandlerReturnStatus}",
    };

    public int SkipSeconds(Command command) =>
        players.Playing.CommandInfoFor(command)?.PreferredIntervals is { Count: > 0 } preferred ? (int)preferred[0] : DefaultSkipSeconds;

    private bool ReadDevice(ProtocolMessage message)
    {
        if (message.Type is ProtocolMessage.Types.Type.DeviceInfoMessage or ProtocolMessage.Types.Type.DeviceInfoUpdateMessage
            && message.GetExtension(DeviceInfoMessageExtensions.DeviceInfoMessage) is { } device)
        {
            OutputDevice = string.IsNullOrEmpty(device.ClusterID) ? device.DeviceUID : device.ClusterID;
        }

        if (message.Type is not ProtocolMessage.Types.Type.VolumeDidChangeMessage
            || message.GetExtension(VolumeDidChangeMessageExtensions.VolumeDidChangeMessage) is not { } change
            || change.OutputDeviceUID != OutputDevice)
        {
            return false;
        }

        volume = change.Volume * 100.0;
        return true;
    }

    public NowPlaying Read(MrpPowerState powerState)
    {
        var player = players.Playing;
        var power = powerState switch
        {
            MrpPowerState.On => true,
            MrpPowerState.Off => false,
            _ => (bool?)null,
        };
        var known = new NowPlaying(PhaseOf(player.PlaybackStateValue))
        {
            PoweredOn = power,
            Volume = players.VolumeControlAbsolute && OutputDevice is not null ? volume : null,
        };
        if (known.Phase is PlaybackPhase.Idle) return known;

        var duration = player.TotalTime;
        return known with
        {
            AppId = Filled(player.Parent?.BundleIdentifier),
            AppName = Filled(player.Parent?.DisplayName),
            Position = player.Position is { } position ? Math.Clamp(position, 0, duration ?? int.MaxValue) : null,
            Duration = duration,
            Shuffle = ShuffleOf(player.CommandInfoFor(Command.ChangeShuffleMode)),
            Repeat = RepeatOf(player.CommandInfoFor(Command.ChangeRepeatMode)),
            Title = Filled(player.Metadata?.Title),
            Artist = Filled(player.Metadata?.TrackArtistName),
            Album = Filled(player.Metadata?.AlbumName),
            Series = Filled(player.Metadata?.SeriesName),
            Season = player.Metadata is { HasSeasonNumber: true } ? player.Metadata.SeasonNumber : null,
            Episode = player.Metadata is { HasEpisodeNumber: true } ? player.Metadata.EpisodeNumber : null,
        };
    }

    private static PlaybackPhase PhaseOf(PlaybackState.Types.Enum? state) => state switch
    {
        PlaybackState.Types.Enum.Playing or PlaybackState.Types.Enum.Seeking => PlaybackPhase.Playing,
        PlaybackState.Types.Enum.Paused => PlaybackPhase.Paused,
        PlaybackState.Types.Enum.Stopped => PlaybackPhase.Stopped,
        PlaybackState.Types.Enum.Interrupted => PlaybackPhase.Loading,
        _ => PlaybackPhase.Idle,
    };

    private static bool? ShuffleOf(CommandInfo? command) =>
        command is { Enabled: true } ? command.ShuffleMode is ShuffleMode.Types.Enum.Albums or ShuffleMode.Types.Enum.Songs : null;

    private static string? RepeatOf(CommandInfo? command) => command switch
    {
        not { Enabled: true } => null,
        { RepeatMode: RepeatMode.Types.Enum.One } => RepeatTokens.Track,
        { RepeatMode: RepeatMode.Types.Enum.All } => RepeatTokens.All,
        _ => RepeatTokens.Off,
    };

    private static string? Filled(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
