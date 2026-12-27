using System.Net.Sockets;
using AppleTvControlLibrary.Auth;
using AppleTvControlLibrary.Mrp.AirPlay;
using AppleTvControlLibrary.Mrp.Auth;
using AppleTvControlLibrary.Mrp.Protobuf;
using AppleTvControlLibrary.Mrp.Protocol;
using AppleTvControlLibrary.Mrp.RemoteControl;
using Google.Protobuf;

namespace Reeve.Plugins.AppleTv.Links;

internal sealed class NowPlayingLink : INowPlayingLink, IMrpProtocolListener
{
    private readonly Lock gate = new();
    private readonly Ap2Session session;
    private readonly MrpProtocol protocol;
    private readonly NowPlayingState state = new();
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private TaskCompletionSource volumeReported = new(TaskCreationOptions.RunContinuationsAsynchronously);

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
            if (AirPlayRefusal.IsOtherDevice(ex)) throw AppleTvUnreachableException.OtherDevice(host, ex);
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
            if (state.Handle(message)) volumeReported.TrySetResult();
        }

        Changed?.Invoke();
    }

    public NowPlaying Read()
    {
        lock (gate) return state.Read(protocol.PowerState);
    }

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
        lock (gate) seconds = state.SkipSeconds(command);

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

    public async Task SetVolumeAsync(double percent, CancellationToken cancellationToken)
    {
        string device;
        Task reported;
        lock (gate)
        {
            device = state.OutputDevice ?? throw new MrpCommandException("no output device");
            volumeReported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            reported = state.HasVolume(percent) ? Task.CompletedTask : volumeReported.Task;
        }

        await protocol.SendAsync(MrpMessages.SetVolume(device, (float)(percent / 100)), cancellationToken).ConfigureAwait(false);
        try
        {
            await reported.WaitAsync(protocol.ResponseTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new MrpProtocolException("It reported no new volume.", ex);
        }
    }

    private async Task RunAsync(ProtocolMessage message, CancellationToken cancellationToken)
    {
        var answer = await protocol.SendAndReceiveAsync(message, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (NowPlayingState.RefusalOf(answer.GetExtension(SendCommandResultMessageExtensions.SendCommandResultMessage)) is { } reason)
            throw new MrpCommandException(reason);
    }

    public ValueTask DisposeAsync()
    {
        protocol.Dispose();
        session.Dispose();
        closed.TrySetResult();
        return ValueTask.CompletedTask;
    }
}
