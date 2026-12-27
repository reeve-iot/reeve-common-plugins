using System.Net.Sockets;
using AppleTvControlLibrary.Auth;
using AppleTvControlLibrary.Mrp.AirPlay;
using AppleTvControlLibrary.Mrp.Auth;
using AppleTvControlLibrary.Mrp.PlayerState;
using AppleTvControlLibrary.Mrp.Protobuf;
using AppleTvControlLibrary.Mrp.Protocol;
using AppleTvControlLibrary.Mrp.RemoteControl;
using Google.Protobuf;

namespace Reeve.Plugins.AppleTv.Links;

internal sealed class NowPlayingLink : INowPlayingLink, IMrpProtocolListener
{
    private const int DefaultSkipSeconds = 15;

    private readonly Lock gate = new();
    private readonly Ap2Session session;
    private readonly MrpProtocol protocol;
    private readonly MrpPlayerStateManager players = new();
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? outputDevice;
    private double? volume;

    private NowPlayingLink(Ap2Session session, HapCredentials credentials)
    {
        this.session = session;
        session.KeepAliveFailed += _ => closed.TrySetResult();
        session.KeepAliveFinished += () => closed.TrySetResult();

        var connection = new AirPlayMrpConnection(session);
        connection.ConnectionLost += _ => closed.TrySetResult();
        protocol = new MrpProtocol(
            connection, new SrpAuthHandler { PairingId = credentials.ClientId },
            new MrpInfoSettings { Name = CompanionLink.ControllerName })
        {
            AsyncSender = connection.SendAsync,
            Listener = this,
        };
        connection.Connect();
    }

    public event Action? Changed;

    public Task Closed => closed.Task;

    public static async Task<NowPlayingLink> OpenAsync(
        string host, int port, HapCredentials credentials, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var session = new Ap2Session(host, port, credentials, new Ap2InfoSettings { Name = CompanionLink.ControllerName });
        await using var abort = limit.Token.Register(session.Dispose).ConfigureAwait(false);
        try
        {
            await session.ConnectAsync(limit.Token).ConfigureAwait(false);
            await session.SetupRemoteControlAsync(limit.Token).ConfigureAwait(false);
            session.StartKeepAlive();
            var link = new NowPlayingLink(session, credentials);
            await link.protocol.StartAsync(cancellationToken: limit.Token).ConfigureAwait(false);
            return link;
        }
        catch (Exception ex)
        {
            session.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            if (AirPlayRefusal.Is(ex)) throw new AppleTvPairingRefusedException("AirPlay", ex);
            if (IsTransport(ex))
                throw new AppleTvUnreachableException($"The Apple TV at {host} did not open an AirPlay remote-control session on port {port}.", ex);
            throw;
        }
    }

    private static bool IsTransport(Exception ex) =>
        ex is SocketException or IOException or OperationCanceledException or TimeoutException or InvalidOperationException
            or MrpProtocolException or KeyNotFoundException;

    void IMrpProtocolListener.MessageReceived(ProtocolMessage message)
    {
        lock (gate)
        {
            players.MessageReceived(message);
            ReadDevice(message);
        }

        Changed?.Invoke();
    }

    private void ReadDevice(ProtocolMessage message)
    {
        if (message.Type is ProtocolMessage.Types.Type.DeviceInfoMessage or ProtocolMessage.Types.Type.DeviceInfoUpdateMessage
            && message.GetExtension(DeviceInfoMessageExtensions.DeviceInfoMessage) is { } device)
        {
            outputDevice = string.IsNullOrEmpty(device.ClusterID) ? device.DeviceUID : device.ClusterID;
        }

        if (message.Type is ProtocolMessage.Types.Type.VolumeDidChangeMessage
            && message.GetExtension(VolumeDidChangeMessageExtensions.VolumeDidChangeMessage) is { } change
            && change.OutputDeviceUID == outputDevice)
        {
            volume = change.Volume * 100.0;
        }
    }

    public NowPlaying Read()
    {
        lock (gate)
        {
            var player = players.Playing;
            var power = protocol.PowerState switch
            {
                MrpPowerState.On => true,
                MrpPowerState.Off => false,
                _ => (bool?)null,
            };
            var known = new NowPlaying(PhaseOf(player.PlaybackStateValue))
            {
                PoweredOn = power,
                Volume = players.VolumeControlAbsolute && outputDevice is not null ? volume : null,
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

    public Task SendAsync(Command command, CancellationToken cancellationToken)
    {
        var message = MrpMessages.Command(command);
        message.GetExtension(SendCommandMessageExtensions.SendCommandMessage).Options = null;
        return RunAsync(message, cancellationToken);
    }

    public Task SkipAsync(bool forward, CancellationToken cancellationToken)
    {
        var command = forward ? Command.SkipForward : Command.SkipBackward;
        int seconds;
        lock (gate)
        {
            var preferred = players.Playing.CommandInfoFor(command)?.PreferredIntervals;
            seconds = preferred is { Count: > 0 } ? (int)preferred[0] : DefaultSkipSeconds;
        }

        return RunAsync(MrpMessages.Command(command, options => options.SkipInterval = seconds), cancellationToken);
    }

    public Task SeekAsync(double seconds, CancellationToken cancellationToken) =>
        RunAsync(MrpMessages.SeekToPosition(seconds), cancellationToken);

    public Task SetShuffleAsync(bool shuffle, CancellationToken cancellationToken) =>
        RunAsync(MrpMessages.Shuffle(shuffle ? ShuffleMode.Types.Enum.Songs : ShuffleMode.Types.Enum.Off), cancellationToken);

    public Task SetRepeatAsync(string repeat, CancellationToken cancellationToken) =>
        RunAsync(MrpMessages.Repeat(repeat switch
        {
            RepeatTokens.Track => RepeatMode.Types.Enum.One,
            RepeatTokens.All => RepeatMode.Types.Enum.All,
            _ => RepeatMode.Types.Enum.Off,
        }), cancellationToken);

    public Task SetVolumeAsync(double percent, CancellationToken cancellationToken) =>
        protocol.SendAsync(
            MrpMessages.SetVolume(outputDevice ?? throw new MrpCommandException("no output device"), (float)(percent / 100)),
            cancellationToken);

    private async Task RunAsync(ProtocolMessage message, CancellationToken cancellationToken)
    {
        var answer = await protocol.SendAndReceiveAsync(message, cancellationToken: cancellationToken).ConfigureAwait(false);
        var error = answer.GetExtension(SendCommandResultMessageExtensions.SendCommandResultMessage)?.SendError;
        if (error is not null and not SendError.Types.Enum.NoError)
            throw new MrpCommandException(error == SendError.Types.Enum.NoCommandHandlers ? "nothing that plays takes it now" : $"{error}");
    }

    public ValueTask DisposeAsync()
    {
        protocol.Dispose();
        session.Dispose();
        closed.TrySetResult();
        return ValueTask.CompletedTask;
    }
}
