using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Reeve.Plugins.ESPHome;

internal readonly record struct ApiFrame(int Type, byte[] Payload);

internal class ApiFramingException(string message) : IOException(message);

public enum ApiEncryptionStatus
{
    None,
    KeyRequired,
    KeyRejected,
    NotEnabledOnNode,
    KeyUnavailable,
    NodeMismatch,
}

internal sealed class ApiEncryptionException(ApiEncryptionStatus status, string message) : ApiFramingException(message)
{
    public ApiEncryptionStatus Status { get; } = status;
}

internal abstract class ApiFrameTransport : IDisposable
{
    internal const int MaxFrameLength = ushort.MaxValue;

    protected readonly SemaphoreSlim writeLock = new(1, 1);

    protected ApiFrameTransport(Stream stream) => Stream = stream;

    protected Stream Stream { get; }

    public abstract ValueTask<ApiFrame?> ReadAsync(CancellationToken cancellationToken);

    public async ValueTask WriteAsync(int type, byte[] payload, CancellationToken cancellationToken)
    {
        await writeLock.WaitAsync(cancellationToken);
        try
        {
            await Stream.WriteAsync(Encode(type, payload), cancellationToken);
        }
        finally
        {
            writeLock.Release();
        }
    }

    protected abstract byte[] Encode(int type, byte[] payload);

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
    }
}

internal sealed class PlaintextFrameTransport(Stream stream) : ApiFrameTransport(stream)
{
    private readonly byte[] singleByte = new byte[1];

    public override async ValueTask<ApiFrame?> ReadAsync(CancellationToken cancellationToken)
    {
        if (await Stream.ReadAsync(singleByte.AsMemory(0, 1), cancellationToken) != 1) return null;
        switch (singleByte[0])
        {
            case 0x00:
                break;
            case 0x01:
                throw new ApiEncryptionException(ApiEncryptionStatus.KeyRequired, "The node requires API encryption");
            default:
                throw new ApiFramingException($"Invalid frame preamble 0x{singleByte[0]:X2}");
        }

        var length = await ReadVarIntAsync(cancellationToken);
        if (length > MaxFrameLength)
        {
            throw new ApiFramingException($"Frame length {length} exceeds the {MaxFrameLength}-byte limit");
        }

        var messageType = await ReadVarIntAsync(cancellationToken);
        var payload = new byte[length];
        var totalRead = 0;
        while (totalRead < length)
        {
            var read = await Stream.ReadAsync(payload.AsMemory(totalRead, (int)length - totalRead), cancellationToken);
            if (read == 0) return null;
            totalRead += read;
        }

        return new ApiFrame((int)messageType, payload);
    }

    protected override byte[] Encode(int type, byte[] payload)
    {
        using var ms = new MemoryStream(payload.Length + 11);
        ms.WriteByte(0x00);
        WriteVarInt(ms, (uint)payload.Length);
        WriteVarInt(ms, (uint)type);
        ms.Write(payload);
        return ms.ToArray();
    }

    private async ValueTask<uint> ReadVarIntAsync(CancellationToken cancellationToken)
    {
        uint result = 0;
        for (var i = 0; ; i++)
        {
            if (await Stream.ReadAsync(singleByte.AsMemory(0, 1), cancellationToken) != 1) throw new EndOfStreamException();
            var b = singleByte[0];
            if (i == 4 && b > 0x0F)
            {
                throw new ApiFramingException("Varint overflows 32 bits");
            }

            result |= (uint)(b & 0x7F) << (7 * i);
            if ((b & 0x80) == 0) return result;
        }
    }

    private static void WriteVarInt(Stream stream, uint value)
    {
        while (value >= 0x80)
        {
            stream.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }
        stream.WriteByte((byte)value);
    }
}

internal sealed class NoiseFrameTransport : ApiFrameTransport
{
    internal const byte FrameIndicator = 0x01;
    internal const byte HandshakeStatusOk = 0x00;
    internal const byte ChosenProtocol = 0x01;
    internal const int MaxHandshakeFrameLength = 512;
    internal const string MacFailureReason = "Handshake MAC failure";
    private const int MessageHeaderLength = 4;

    private readonly NoiseCipherState send;
    private readonly NoiseCipherState receive;
    private readonly byte[] header = new byte[3];
    private readonly object receiveGate = new();
    private int disposed;

    private NoiseFrameTransport(Stream stream, NoiseCipherState send, NoiseCipherState receive, string? nodeName, string? nodeMac)
        : base(stream)
    {
        this.send = send;
        this.receive = receive;
        NodeName = nodeName;
        NodeMac = nodeMac;
    }

    public string? NodeName { get; }
    public string? NodeMac { get; }

    public static async Task<NoiseFrameTransport> HandshakeAsync(Stream stream, byte[] psk, CancellationToken cancellationToken,
        byte[]? ephemeralPrivateKey = null)
    {
        using var handshake = new NoiseHandshake(psk, ephemeralPrivateKey);
        var message1 = handshake.WriteMessage1();
        byte[] clientHello = [FrameIndicator, 0x00, 0x00];
        await stream.WriteAsync((byte[])[.. clientHello, .. Frame([HandshakeStatusOk, .. message1])], cancellationToken);

        var serverHello = await ReadHandshakeFrameAsync(stream, cancellationToken);
        if (serverHello.Length == 0)
        {
            throw new ApiFramingException("The node's encryption hello is empty");
        }

        if (serverHello[0] != ChosenProtocol)
        {
            throw new ApiFramingException($"The node chose unknown encryption protocol 0x{serverHello[0]:X2}");
        }

        var (nodeName, nodeMac) = ParseServerHello(serverHello);

        var reply = await ReadHandshakeFrameAsync(stream, cancellationToken);
        if (reply.Length == 0)
        {
            throw new ApiFramingException("The node's encryption handshake reply is empty");
        }

        if (reply[0] != HandshakeStatusOk)
        {
            var reason = Encoding.ASCII.GetString(reply, 1, reply.Length - 1);
            if (reason == MacFailureReason)
            {
                throw new ApiEncryptionException(ApiEncryptionStatus.KeyRejected, "The node rejected the API encryption key");
            }

            throw new ApiFramingException($"The node refused the encryption handshake: {Printable(reason)}");
        }

        try
        {
            handshake.ReadMessage2(reply.AsSpan(1));
        }
        catch (CryptographicException)
        {
            throw new ApiEncryptionException(ApiEncryptionStatus.KeyRejected, "The node's handshake does not authenticate with the API encryption key");
        }
        catch (InvalidOperationException)
        {
            throw new ApiFramingException("The node sent an invalid ephemeral key");
        }

        var (sendCipher, receiveCipher) = handshake.Split();
        return new NoiseFrameTransport(stream, sendCipher, receiveCipher,
            nodeName is null ? null : Printable(nodeName), nodeMac is null ? null : Printable(nodeMac));
    }

    public override async ValueTask<ApiFrame?> ReadAsync(CancellationToken cancellationToken)
    {
        var length = await ReadHeaderAsync(Stream, header, cancellationToken);
        if (length is null) return null;

        var ciphertext = new byte[length.Value];
        await Stream.ReadExactlyAsync(ciphertext, cancellationToken);

        byte[] plaintext;
        lock (receiveGate)
        {
            ThrowIfDisposed();
            try
            {
                plaintext = receive.Decrypt([], ciphertext);
            }
            catch (CryptographicException)
            {
                throw new ApiFramingException("An encrypted frame failed authentication");
            }
        }

        if (plaintext.Length < MessageHeaderLength)
        {
            throw new ApiFramingException($"Decrypted frame of {plaintext.Length} bytes is shorter than its message header");
        }

        var type = BinaryPrimitives.ReadUInt16BigEndian(plaintext);
        var dataLength = BinaryPrimitives.ReadUInt16BigEndian(plaintext.AsSpan(2));
        if (dataLength > plaintext.Length - MessageHeaderLength)
        {
            throw new ApiFramingException($"Message length {dataLength} exceeds the {plaintext.Length - MessageHeaderLength} decrypted bytes");
        }

        return new ApiFrame(type, plaintext.AsSpan(MessageHeaderLength, dataLength).ToArray());
    }

    protected override byte[] Encode(int type, byte[] payload)
    {
        ThrowIfDisposed();
        var maxPayload = MaxFrameLength - NoiseCipherState.TagLength - MessageHeaderLength;
        if (payload.Length > maxPayload)
        {
            throw new ArgumentException($"Message of {payload.Length} bytes exceeds the {maxPayload}-byte encrypted frame limit", nameof(payload));
        }

        var plaintext = new byte[MessageHeaderLength + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(plaintext, (ushort)type);
        BinaryPrimitives.WriteUInt16BigEndian(plaintext.AsSpan(2), (ushort)payload.Length);
        payload.CopyTo(plaintext.AsSpan(MessageHeaderLength));
        return Frame(send.Encrypt([], plaintext));
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            throw new ApiFramingException("The encrypted session is closed");
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing || Interlocked.Exchange(ref disposed, 1) != 0) return;
        lock (receiveGate)
        {
            receive.Dispose();
        }

        if (writeLock.Wait(TimeSpan.FromSeconds(5)))
        {
            try
            {
                send.Dispose();
            }
            finally
            {
                writeLock.Release();
            }
        }
    }

    private static byte[] Frame(byte[] body)
    {
        var frame = new byte[3 + body.Length];
        frame[0] = FrameIndicator;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1), (ushort)body.Length);
        body.CopyTo(frame.AsSpan(3));
        return frame;
    }

    private static async Task<byte[]> ReadHandshakeFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        var length = await ReadHeaderAsync(stream, new byte[3], cancellationToken)
            ?? throw new ApiFramingException("The node closed the connection during the encryption handshake");
        if (length > MaxHandshakeFrameLength)
        {
            throw new ApiFramingException($"Handshake frame length {length} exceeds the {MaxHandshakeFrameLength}-byte limit");
        }

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellationToken);
        return body;
    }

    private static async Task<int?> ReadHeaderAsync(Stream stream, byte[] header, CancellationToken cancellationToken)
    {
        if (await stream.ReadAtLeastAsync(header.AsMemory(0, 1), 1, throwOnEndOfStream: false, cancellationToken) == 0)
        {
            return null;
        }

        switch (header[0])
        {
            case FrameIndicator:
                break;
            case 0x00:
                throw new ApiEncryptionException(ApiEncryptionStatus.NotEnabledOnNode, "The node answered in plaintext; API encryption is not enabled on it");
            default:
                throw new ApiFramingException($"Invalid frame preamble 0x{header[0]:X2}");
        }

        await stream.ReadExactlyAsync(header.AsMemory(1, 2), cancellationToken);
        return BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(1));
    }

    private static (string? Name, string? Mac) ParseServerHello(byte[] serverHello)
    {
        ReadOnlySpan<byte> rest = serverHello.AsSpan(1);
        var name = TakeNulTerminated(ref rest);
        var mac = TakeNulTerminated(ref rest);
        return (name, mac);
    }

    private static string? TakeNulTerminated(ref ReadOnlySpan<byte> rest)
    {
        if (rest.IsEmpty) return null;
        var end = rest.IndexOf((byte)0);
        if (end < 0) end = rest.Length;
        var value = Encoding.ASCII.GetString(rest[..end]);
        rest = end < rest.Length ? rest[(end + 1)..] : [];
        return value;
    }

    private static string Printable(string value)
    {
        var builder = new StringBuilder(Math.Min(value.Length, 64));
        foreach (var c in value.Take(64))
        {
            builder.Append(c is >= ' ' and <= '~' ? c : '?');
        }
        return builder.ToString();
    }
}
