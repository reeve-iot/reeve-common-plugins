using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.MideaAc.Protocol;

internal sealed record MideaConnectionOptions
{
    public required ulong DeviceId { get; init; }

    public required byte[] Token { get; init; }

    public required byte[] Key { get; init; }

    public TimeSpan HandshakeSettleDelay { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan ResponseTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

internal sealed partial class MideaConnection : IAsyncDisposable
{
    private readonly IMideaTransport transport;
    private readonly MideaConnectionOptions options;
    private readonly ILogger logger;
    private readonly TimeProvider timeProvider;

    private readonly SemaphoreSlim exchangeLock = new(1, 1);

    private readonly List<byte> receiveBuffer = [];
    private readonly byte[] readChunk = new byte[4096];

    private byte[]? sessionKey;
    private byte messageId;
    private ushort packetId;
    private int disposed;

    public MideaConnection(
        IMideaTransport transport,
        MideaConnectionOptions options,
        ILogger logger,
        TimeProvider? timeProvider = null)
    {
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.timeProvider = timeProvider ?? TimeProvider.System;

        if (options.Token.Length != 64)
        {
            throw new ArgumentException($"Token must be 64 bytes, got {options.Token.Length}.", nameof(options));
        }

        if (options.Key.Length != MideaSecurity.SessionKeyLength)
        {
            throw new ArgumentException(
                $"Key must be {MideaSecurity.SessionKeyLength} bytes, got {options.Key.Length}.", nameof(options));
        }
    }

    public bool IsFaulted { get; private set; }

    public bool IsAuthenticated => sessionKey is not null;

    public DateTimeOffset? LastExchangeUtc { get; private set; }

    public async Task OpenAsync(CancellationToken cancellationToken)
    {
        ThrowIfUnusable();

        if (IsAuthenticated)
        {
            throw new InvalidOperationException(
                "This connection is already authenticated. Re-handshaking on an open socket is not " +
                "supported by the device — close this connection and open a new one.");
        }

        try
        {
            await transport.ConnectAsync(cancellationToken).ConfigureAwait(false);

            var request = Midea8370Codec.Encode(
                options.Token, Midea8370MessageType.HandshakeRequest, NextCorrelation(), sessionKey: []);

            await transport.WriteAsync(request, cancellationToken).ConfigureAwait(false);

            using var handshakeTimeout = NewResponseTimeout(cancellationToken);
            var reply = await ReceiveMessageAsync([], handshakeTimeout.Token, cancellationToken).ConfigureAwait(false);

            if (reply.MessageType == Midea8370MessageType.Error)
            {
                throw new MideaAuthenticationException(
                    "The air conditioner answered the handshake with an error envelope (8370 type 0x0F), " +
                    "which is how it reports a token that does not belong to it.");
            }

            if (reply.MessageType != Midea8370MessageType.HandshakeResponse)
            {
                throw new MideaProtocolException(
                    $"Expected a handshake reply (type 0x{Midea8370MessageType.HandshakeResponse:x2}), " +
                    $"got type 0x{reply.MessageType:x2}.");
            }

            sessionKey = MideaSecurity.DeriveSessionKey(reply.Payload, options.Key);

            logger.LogDebug("Handshake with the air conditioner succeeded; session key established.");
        }
        catch (MideaAuthenticationException)
        {
            IsFaulted = true;
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            IsFaulted = true;
            throw ex as MideaProtocolException ?? new MideaProtocolException($"Opening the connection failed: {ex.Message}", ex);
        }

        if (options.HandshakeSettleDelay > TimeSpan.Zero)
        {
            await Task.Delay(options.HandshakeSettleDelay, timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <param name="expectedReplyCommandId">
    /// The command id a reply to this request carries. A reply with another id is skipped until one with this id
    /// arrives or the response timeout ends, because the device does not echo anything that pairs a reply with its
    /// request: a report sent earlier (or replayed on the path) can still be in flight. <c>null</c> takes the first
    /// reply, whatever its id.
    /// </param>
    public async Task<MideaParsedFrame> RequestAsync(
        MideaFrameType frameType,
        byte commandId,
        ReadOnlyMemory<byte> body,
        CancellationToken cancellationToken,
        byte? expectedReplyCommandId = null)
    {
        ThrowIfUnusable();

        var key = sessionKey ?? throw new InvalidOperationException("Connection is not authenticated; call OpenAsync first.");

        await exchangeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfUnusable();

            DiscardBufferedMessages(key);

            var frame = MideaFrame.Build(frameType, commandId, body.Span, unchecked(messageId++));
            var packet = Midea5a5aPacket.Build(frame, options.DeviceId, timeProvider.GetLocalNow());
            var envelope = Midea8370Codec.Encode(packet, Midea8370MessageType.EncryptedRequest, NextCorrelation(), key);

            await transport.WriteAsync(envelope, cancellationToken).ConfigureAwait(false);

            // One deadline for the whole exchange, so a stream of unrelated replies cannot extend the wait.
            using var timeout = NewResponseTimeout(cancellationToken);
            while (true)
            {
                var reply = await ReceiveMessageAsync(key, timeout.Token, cancellationToken).ConfigureAwait(false);

                if (reply.MessageType != Midea8370MessageType.EncryptedResponse)
                {
                    throw Fault($"Expected an encrypted reply, got envelope type 0x{reply.MessageType:x2}.");
                }

                if (!Midea5a5aPacket.TryUnwrap(reply.Payload, out var replyFrame, out var packetError))
                {
                    throw Fault($"Reply packet rejected: {packetError}");
                }

                if (!MideaFrame.TryParse(replyFrame, out var parsed, out var frameError))
                {
                    throw Fault($"Reply frame rejected: {frameError}");
                }

                if (expectedReplyCommandId is { } expected && parsed.CommandId != expected)
                {
                    LogUnexpectedMessageSkipped(logger, parsed.CommandId, expected, commandId);
                    continue;
                }

                if (!parsed.PayloadCrcValid)
                {
                    LogPayloadCrcMismatch(logger, commandId);
                }

                LastExchangeUtc = timeProvider.GetUtcNow();
                return parsed;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not MideaProtocolException)
        {
            throw Fault($"Exchange failed: {ex.Message}", ex);
        }
        finally
        {
            exchangeLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1)
        {
            return;
        }

        IsFaulted = true;

        await transport.DisposeAsync().ConfigureAwait(false);

        if (sessionKey is not null)
        {
            CryptographicOperations.ZeroMemory(sessionKey);
            sessionKey = null;
        }
    }

    private CancellationTokenSource NewResponseTimeout(CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.ResponseTimeout);
        return timeout;
    }

    private async Task<Midea8370Message> ReceiveMessageAsync(
        byte[] key, CancellationToken timeoutToken, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (TryTakeBufferedMessage(key, out var message))
            {
                return message;
            }

            int read;
            try
            {
                read = await transport.ReadAsync(readChunk, timeoutToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw Fault($"The device did not answer within {options.ResponseTimeout.TotalSeconds:0.#} s.");
            }

            if (read <= 0)
            {
                throw Fault(receiveBuffer.Count > 0
                    ? $"The connection ended in the middle of a message ({receiveBuffer.Count} bytes buffered)."
                    : "The connection was closed by the device.");
            }

            receiveBuffer.AddRange(readChunk.AsSpan(0, read));
        }
    }

    // A complete message already buffered before the request is written cannot be its answer: it arrived together
    // with an earlier reply (an unsolicited report, or a message replayed on the path). A trailing partial message
    // stays, since dropping its bytes would lose the stream's framing; it and anything still in the socket are left to
    // the reply's command-id check in RequestAsync. The device does not echo the 8370 correlation, so a stale message
    // that carries the same command id as the expected reply cannot be told apart from it.
    private void DiscardBufferedMessages(byte[] key)
    {
        var discarded = 0;
        while (TryTakeBufferedMessage(key, out _))
        {
            discarded++;
        }

        if (discarded > 0)
        {
            LogBufferedMessagesDiscarded(logger, discarded);
        }
    }

    private bool TryTakeBufferedMessage(byte[] key, out Midea8370Message message)
    {
        message = default;

        if (receiveBuffer.Count == 0)
        {
            return false;
        }

        var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(receiveBuffer);
        var status = Midea8370Codec.TryDecode(span, key, out message, out var consumed, out var error);

        switch (status)
        {
            case Midea8370DecodeStatus.Ok:
                receiveBuffer.RemoveRange(0, consumed);
                return true;

            case Midea8370DecodeStatus.Invalid:
                throw Fault($"Reply envelope rejected: {error}");

            default:
                return false;
        }
    }

    private ushort NextCorrelation()
    {
        var current = packetId;
        packetId = (ushort)((packetId + 1) & 0x0FFF);
        return current;
    }

    private MideaProtocolException Fault(string message, Exception? inner = null)
    {
        IsFaulted = true;
        return inner is null ? new MideaProtocolException(message) : new MideaProtocolException(message, inner);
    }

    private void ThrowIfUnusable()
    {
        ObjectDisposedException.ThrowIf(disposed == 1, this);

        if (IsFaulted)
        {
            throw new MideaProtocolException(
                "This connection has faulted and cannot be reused. Dispose it and open a new one — " +
                "the protocol offers no way to resynchronise a broken stream.");
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Skipped a 0x{Got:X2} message while waiting for the 0x{Expected:X2} reply to command 0x{Command:X2}.")]
    private static partial void LogUnexpectedMessageSkipped(ILogger logger, byte got, byte expected, byte command);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Reply to command 0x{Command:X2} carried a payload CRC that did not match.")]
    private static partial void LogPayloadCrcMismatch(ILogger logger, byte command);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Discarded {Count} message(s) the device sent before this request.")]
    private static partial void LogBufferedMessagesDiscarded(ILogger logger, int count);
}
