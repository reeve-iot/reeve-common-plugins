using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Reeve.Plugins.Broadlink.Protocol;

internal sealed class BroadlinkSession : IAsyncDisposable
{
    private const int RecentCounters = 64;

    private readonly Func<IBroadlinkTransport> openTransport;
    private readonly IBroadlinkTransport transport;
    private readonly TimeProvider time;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Queue<ushort> recent = new();

    private IBroadlinkTransport? helloTransport;
    private byte[] key = BroadlinkWire.InitialKey;
    private uint sessionId;
    private ushort count = (ushort)RandomNumberGenerator.GetInt32(0x8000, 0x10000);

    public BroadlinkSession(Func<IBroadlinkTransport> openTransport, TimeProvider? time = null)
    {
        this.openTransport = openTransport;
        transport = openTransport();
        this.time = time ?? TimeProvider.System;
    }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan ResendInterval { get; init; } = TimeSpan.FromSeconds(1);

    public BroadlinkHello? Device { get; private set; }

    public async Task<BroadlinkHello> HelloAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Device = await HelloLockedAsync(cancellationToken).ConfigureAwait(false);
            return Device;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task VerifyDeviceAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RequireSameDeviceAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task AuthenticateAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await AuthenticateLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<byte[]> RequestAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var reply = await SendFrameAsync(BroadlinkWire.CommandRequest, payload, cancellationToken).ConfigureAwait(false);
            var error = BroadlinkWire.ReplyError(reply);
            if (error is BroadlinkDeviceException.LoggedOut or BroadlinkDeviceException.ControlKeyExpired
                or BroadlinkDeviceException.ControlIdError)
            {
                await RequireSameDeviceAsync(cancellationToken).ConfigureAwait(false);
                await AuthenticateLockedAsync(cancellationToken).ConfigureAwait(false);
                reply = await SendFrameAsync(BroadlinkWire.CommandRequest, payload, cancellationToken).ConfigureAwait(false);
                error = BroadlinkWire.ReplyError(reply);
            }

            if (error != 0)
            {
                throw new BroadlinkDeviceException(error);
            }

            return BroadlinkWire.DecryptReplyPayload(key, reply);
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await transport.DisposeAsync().ConfigureAwait(false);
        if (helloTransport is { } pending)
        {
            await pending.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<BroadlinkHello> HelloLockedAsync(CancellationToken cancellationToken)
    {
        var opened = openTransport();
        await using (opened.ConfigureAwait(false))
        {
            helloTransport = opened;
            try
            {
                var reply = await ExchangeAsync(
                    opened,
                    BroadlinkWire.BuildHello(time.GetUtcNow()),
                    datagram => BroadlinkWire.TryParseHello(datagram) is not null,
                    cancellationToken).ConfigureAwait(false);
                return BroadlinkWire.TryParseHello(reply)!;
            }
            finally
            {
                helloTransport = null;
            }
        }
    }

    private async Task RequireSameDeviceAsync(CancellationToken cancellationToken)
    {
        var known = Device!;
        var found = await HelloLockedAsync(cancellationToken).ConfigureAwait(false);
        if (found.DeviceType != known.DeviceType || !found.Mac.AsSpan().SequenceEqual(known.Mac))
        {
            throw new BroadlinkReplacedException(known.MacText, found.MacText);
        }
    }

    private async Task AuthenticateLockedAsync(CancellationToken cancellationToken)
    {
        sessionId = 0;
        key = BroadlinkWire.InitialKey;
        var reply = await SendFrameAsync(BroadlinkWire.AuthRequest, BroadlinkWire.BuildAuthPayload(), cancellationToken)
            .ConfigureAwait(false);
        var error = BroadlinkWire.ReplyError(reply);
        if (error != 0)
        {
            throw new BroadlinkDeviceException(error);
        }

        var payload = BroadlinkWire.DecryptReplyPayload(key, reply);
        if (payload.Length < 0x14)
        {
            throw new BroadlinkProtocolException("The device answered the authentication with a payload that is too short.");
        }

        sessionId = BinaryPrimitives.ReadUInt32LittleEndian(payload);
        key = payload[0x04..0x14];
    }

    private Task<byte[]> SendFrameAsync(ushort packetType, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var device = Device ?? throw new InvalidOperationException("The device has not answered a hello yet.");
        count = (ushort)((count + 1) | 0x8000);
        var sent = count;
        recent.Enqueue(sent);
        if (recent.Count > RecentCounters)
        {
            recent.Dequeue();
        }

        var frame = BroadlinkWire.BuildFrame(device.DeviceType, packetType, sent, device.Mac, sessionId, key, payload.Span);
        return ExchangeAsync(transport, frame, reply => IsReplyTo(reply, sent), cancellationToken);
    }

    private bool IsReplyTo(byte[] reply, ushort sent)
    {
        if (!BroadlinkWire.IsIntactReply(reply))
        {
            return false;
        }

        var answered = BroadlinkWire.ReplyCount(reply);
        return answered == sent || !recent.Contains(answered);
    }

    private async Task<byte[]> ExchangeAsync(
        IBroadlinkTransport channel, byte[] datagram, Func<byte[], bool> accepts, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(Timeout, time);
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            while (true)
            {
                await channel.SendAsync(datagram, overall.Token).ConfigureAwait(false);
                using var resend = new CancellationTokenSource(ResendInterval, time);
                using var slot = CancellationTokenSource.CreateLinkedTokenSource(overall.Token, resend.Token);
                try
                {
                    while (true)
                    {
                        var reply = await channel.ReceiveAsync(slot.Token).ConfigureAwait(false);
                        if (accepts(reply))
                        {
                            return reply;
                        }
                    }
                }
                catch (OperationCanceledException) when (resend.IsCancellationRequested && !overall.IsCancellationRequested)
                {
                }
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new BroadlinkTimeoutException(Timeout);
        }
    }
}
