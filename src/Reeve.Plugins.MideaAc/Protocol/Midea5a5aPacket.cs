using System.Globalization;

namespace Reeve.Plugins.MideaAc.Protocol;

internal static class Midea5a5aPacket
{
    public const int HeaderLength = 40;

    public const int MinimumPacketLength = HeaderLength + 16 + MideaSecurity.PacketSignatureLength;

    public static byte[] Build(ReadOnlySpan<byte> frame, ulong deviceId, DateTimeOffset timestamp)
    {
        var body = MideaSecurity.EncryptCommandBody(frame);
        var packet = new byte[HeaderLength + body.Length + MideaSecurity.PacketSignatureLength];

        packet[0] = 0x5A;
        packet[1] = 0x5A;
        packet[2] = 0x01;
        packet[3] = 0x11;
        packet[6] = 0x20;
        packet[7] = 0x00;

        WriteTimestamp(packet.AsSpan(12, 8), timestamp);
        BitConverter.TryWriteBytes(packet.AsSpan(20, 8), deviceId);
        if (!BitConverter.IsLittleEndian)
        {
            packet.AsSpan(20, 8).Reverse();
        }

        body.CopyTo(packet.AsSpan(HeaderLength));

        packet[4] = (byte)(packet.Length & 0xFF);
        packet[5] = (byte)((packet.Length >> 8) & 0xFF);

        MideaSecurity.SignPacket(packet.AsSpan(0, packet.Length - MideaSecurity.PacketSignatureLength))
            .CopyTo(packet.AsSpan(packet.Length - MideaSecurity.PacketSignatureLength));

        return packet;
    }

    public static bool TryUnwrap(ReadOnlySpan<byte> packet, out byte[] frame, out string? error)
    {
        frame = [];

        if (packet.Length < MinimumPacketLength)
        {
            error = $"Packet is {packet.Length} bytes, minimum is {MinimumPacketLength}.";
            return false;
        }

        if (packet[0] != 0x5A || packet[1] != 0x5A)
        {
            error = $"Packet does not start with 5a5a (got {packet[0]:x2}{packet[1]:x2}).";
            return false;
        }

        var declaredLength = packet[4] | (packet[5] << 8);
        if (declaredLength != packet.Length)
        {
            error = $"Packet declares {declaredLength} bytes but is {packet.Length}.";
            return false;
        }

        if (!MideaSecurity.VerifyPacketSignature(packet))
        {
            error = "Packet signature does not verify.";
            return false;
        }

        try
        {
            frame = MideaSecurity.DecryptCommandBody(packet[HeaderLength..^MideaSecurity.PacketSignatureLength]);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            error = $"Packet body could not be decrypted: {ex.Message}";
            return false;
        }

        error = null;
        return true;
    }

    private static void WriteTimestamp(Span<byte> destination, DateTimeOffset timestamp)
    {
        var text = timestamp.ToString("yyyyMMddHHmmssff", CultureInfo.InvariantCulture);

        for (var i = 0; i < 8; i++)
        {
            var pair = text.AsSpan(i * 2, 2);
            destination[7 - i] = byte.Parse(pair, NumberStyles.Integer, CultureInfo.InvariantCulture);
        }
    }
}
