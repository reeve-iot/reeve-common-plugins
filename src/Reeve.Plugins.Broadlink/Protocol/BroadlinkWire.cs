using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Reeve.Plugins.Broadlink.Protocol;

internal sealed record BroadlinkHello(ushort DeviceType, byte[] Mac, string Name, bool Locked)
{
    public string MacText => Convert.ToHexString(Mac).ToLowerInvariant();
}

internal static class BroadlinkWire
{
    public const int HeaderLength = 0x38;
    public const int HelloReplyLength = 0x80;
    public const ushort AuthRequest = 0x65;
    public const ushort CommandRequest = 0x6A;

    private const int MinimumReplyLength = 0x30;
    private const int ChecksumSeed = 0xBEAF;

    private static readonly byte[] Magic = [0x5A, 0xA5, 0xAA, 0x55, 0x5A, 0xA5, 0xAA, 0x55];

    public static readonly byte[] InitialKey = Convert.FromHexString("097628343fe99e23765c1513accf8b02");
    public static readonly byte[] InitialVector = Convert.FromHexString("562e17996d093d28ddb3ba695a2e6f58");

    public static ushort Checksum(ReadOnlySpan<byte> data)
    {
        var sum = ChecksumSeed;
        foreach (var value in data)
        {
            sum += value;
        }

        return (ushort)(sum & 0xFFFF);
    }

    public static byte[] BuildHello(DateTimeOffset utcNow)
    {
        var packet = new byte[0x30];
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0x0C), (ushort)utcNow.Year);
        packet[0x0E] = (byte)utcNow.Minute;
        packet[0x0F] = (byte)utcNow.Hour;
        packet[0x10] = (byte)(utcNow.Year % 100);
        packet[0x11] = (byte)(utcNow.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)utcNow.DayOfWeek);
        packet[0x12] = (byte)utcNow.Day;
        packet[0x13] = (byte)utcNow.Month;
        packet[0x26] = 6;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0x20), Checksum(packet));
        return packet;
    }

    public static byte[] BuildPing()
    {
        var packet = new byte[0x30];
        packet[0x26] = 1;
        return packet;
    }

    public static BroadlinkHello? TryParseHello(ReadOnlySpan<byte> reply)
    {
        if (reply.Length < HelloReplyLength)
        {
            return null;
        }

        var deviceType = BinaryPrimitives.ReadUInt16LittleEndian(reply[0x34..]);
        var mac = reply[0x3A..0x40].ToArray();
        Array.Reverse(mac);
        var nameBytes = reply[0x40..];
        var end = nameBytes.IndexOf((byte)0);
        var name = Encoding.UTF8.GetString(end < 0 ? nameBytes : nameBytes[..end]);
        return new BroadlinkHello(deviceType, mac, name, reply[0x7F] != 0);
    }

    public static byte[] BuildAuthPayload()
    {
        var payload = new byte[0x50];
        payload.AsSpan(0x04, 16).Fill(0x31);
        payload[0x1E] = 0x01;
        payload[0x2D] = 0x01;
        "Test 1"u8.CopyTo(payload.AsSpan(0x30));
        return payload;
    }

    public static byte[] BuildFrame(
        ushort deviceType, ushort packetType, ushort count, ReadOnlySpan<byte> mac, uint sessionId, byte[] key,
        ReadOnlySpan<byte> payload)
    {
        var padded = new byte[(payload.Length + 15) / 16 * 16];
        payload.CopyTo(padded);
        var encrypted = Encrypt(key, padded);

        var packet = new byte[HeaderLength + encrypted.Length];
        Magic.CopyTo(packet, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0x24), deviceType);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0x26), packetType);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0x28), count);
        for (var i = 0; i < 6; i++)
        {
            packet[0x2A + i] = mac[5 - i];
        }

        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(0x30), sessionId);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0x34), Checksum(payload));
        encrypted.CopyTo(packet, HeaderLength);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0x20), Checksum(packet));
        return packet;
    }

    public static bool IsIntactReply(ReadOnlySpan<byte> reply)
    {
        if (reply.Length < MinimumReplyLength)
        {
            return false;
        }

        var stated = BinaryPrimitives.ReadUInt16LittleEndian(reply[0x20..]);
        var actual = (ushort)((Checksum(reply) - reply[0x20] - reply[0x21]) & 0xFFFF);
        return stated == actual;
    }

    public static ushort ReplyCount(ReadOnlySpan<byte> reply) => BinaryPrimitives.ReadUInt16LittleEndian(reply[0x28..]);

    public static short ReplyError(ReadOnlySpan<byte> reply) => BinaryPrimitives.ReadInt16LittleEndian(reply[0x22..]);

    public static byte[] DecryptReplyPayload(byte[] key, ReadOnlySpan<byte> reply)
    {
        if (reply.Length <= HeaderLength)
        {
            return [];
        }

        var encrypted = reply[HeaderLength..];
        if (encrypted.Length % 16 != 0)
        {
            throw new BroadlinkProtocolException(
                $"The device sent an encrypted payload of {encrypted.Length} bytes, which is not a whole number of AES blocks.");
        }

        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCbc(encrypted, InitialVector, PaddingMode.None);
    }

    private static byte[] Encrypt(byte[] key, ReadOnlySpan<byte> padded)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.EncryptCbc(padded, InitialVector, PaddingMode.None);
    }
}
