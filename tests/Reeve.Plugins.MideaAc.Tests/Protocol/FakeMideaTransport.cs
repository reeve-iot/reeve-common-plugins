using System.Security.Cryptography;
using Reeve.Plugins.MideaAc.Protocol;

namespace Reeve.Plugins.MideaAc.Tests.Protocol;

internal sealed class FakeMideaTransport : IMideaTransport
{
    private readonly Queue<byte[]> pending = new();
    private byte[]? current;
    private int offset;

    public List<byte[]> Writes { get; } = [];

    public Func<byte[], IEnumerable<byte[]>>? OnWrite { get; set; }

    public bool EndStreamWhenDrained { get; set; } = true;

    public bool IsConnected { get; private set; }

    public bool IsDisposed { get; private set; }

    public ValueTask ConnectAsync(CancellationToken cancellationToken)
    {
        IsConnected = true;
        return ValueTask.CompletedTask;
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        Writes.Add(buffer.ToArray());

        foreach (var reply in OnWrite?.Invoke(Writes[^1]) ?? [])
        {
            pending.Enqueue(reply);
        }

        return ValueTask.CompletedTask;
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (current is null || offset >= current.Length)
        {
            if (pending.Count == 0)
            {
                if (EndStreamWhenDrained)
                {
                    return 0;
                }

                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }

            current = pending.Dequeue();
            offset = 0;
        }

        var count = Math.Min(buffer.Length, current.Length - offset);
        current.AsSpan(offset, count).CopyTo(buffer.Span);
        offset += count;
        return count;
    }

    public ValueTask DisposeAsync()
    {
        IsDisposed = true;
        return ValueTask.CompletedTask;
    }
}

internal static class FakeMideaDevice
{
    public static byte[] HandshakeReply(byte[] key, byte[] plain)
    {
        var body = new byte[MideaSecurity.HandshakeResponseLength];
        MideaSecurity.EncryptSession(key, plain).CopyTo(body, 0);
        SHA256.HashData(plain).CopyTo(body, MideaSecurity.SessionKeyLength);

        return Midea8370Codec.Encode(body, Midea8370MessageType.HandshakeResponse, 0xCE47, sessionKey: []);
    }

    public static byte[] RejectedHandshakeReply(byte[] key)
    {
        var reply = HandshakeReply(key, RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength));
        reply[^1] ^= 0x01;
        return reply;
    }

    public static byte[] SessionKeyFor(byte[] key, byte[] plain) =>
        key.Zip(plain, (a, b) => (byte)(a ^ b)).ToArray();

    public static byte[] Reply(byte[] sessionKey, ulong deviceId, byte[] frame) =>
        Midea8370Codec.Encode(
            Midea5a5aPacket.Build(frame, deviceId, DateTimeOffset.Now),
            Midea8370MessageType.EncryptedResponse,
            0x0001,
            sessionKey);
}
