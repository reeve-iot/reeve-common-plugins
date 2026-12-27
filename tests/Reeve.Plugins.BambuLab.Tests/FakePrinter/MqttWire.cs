using System.Buffers.Binary;
using System.Text;

namespace Reeve.Plugins.BambuLab.Tests.FakePrinter;

internal readonly record struct MqttPacket(int Type, int Flags, byte[] Body);

internal static class MqttWire
{
    public const int ConnectType = 1;
    public const int SubscribeType = 8;
    public const int PublishType = 3;
    public const int PingRequestType = 12;

    public static async Task<MqttPacket?> ReadPacketAsync(Stream stream, CancellationToken ct)
    {
        var first = new byte[1];
        if (await stream.ReadAsync(first, ct) == 0)
        {
            return null;
        }

        var length = 0;
        var shift = 0;
        while (true)
        {
            var next = new byte[1];
            await stream.ReadExactlyAsync(next, ct);
            length |= (next[0] & 0x7F) << shift;
            if ((next[0] & 0x80) == 0)
            {
                break;
            }

            shift += 7;
            if (shift > 21)
            {
                throw new InvalidDataException("The remaining length is longer than four bytes.");
            }
        }

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, ct);
        return new MqttPacket(first[0] >> 4, first[0] & 0x0F, body);
    }

    public static (string? Username, string? Password) ParseConnect(byte[] body)
    {
        var offset = 0;
        ReadString(body, ref offset);
        offset++;
        var flags = body[offset++];
        offset += 2;
        ReadString(body, ref offset);
        if ((flags & 0x04) != 0)
        {
            ReadString(body, ref offset);
            ReadString(body, ref offset);
        }

        var username = (flags & 0x80) != 0 ? ReadString(body, ref offset) : null;
        var password = (flags & 0x40) != 0 ? ReadString(body, ref offset) : null;
        return (username, password);
    }

    public static (ushort PacketId, string Topic) ParseSubscribe(byte[] body)
    {
        var offset = 2;
        return (BinaryPrimitives.ReadUInt16BigEndian(body), ReadString(body, ref offset));
    }

    public static (string Topic, byte[] Payload) ParsePublish(int flags, byte[] body)
    {
        var offset = 0;
        var topic = ReadString(body, ref offset);
        if ((flags & 0x06) != 0)
        {
            offset += 2;
        }

        return (topic, body[offset..]);
    }

    public static byte[] ConnAck(byte returnCode) => [0x20, 0x02, 0x00, returnCode];

    public static byte[] SubAck(ushort packetId, byte result) =>
        [0x90, 0x03, (byte)(packetId >> 8), (byte)packetId, result];

    public static byte[] PingResponse() => [0xD0, 0x00];

    public static byte[] Publish(string topic, byte[] payload)
    {
        var name = Encoding.UTF8.GetBytes(topic);
        var remaining = 2 + name.Length + payload.Length;
        var packet = new List<byte>(remaining + 5) { 0x30 };
        do
        {
            var digit = (byte)(remaining % 128);
            remaining /= 128;
            packet.Add(remaining > 0 ? (byte)(digit | 0x80) : digit);
        }
        while (remaining > 0);

        packet.Add((byte)(name.Length >> 8));
        packet.Add((byte)name.Length);
        packet.AddRange(name);
        packet.AddRange(payload);
        return [.. packet];
    }

    private static string ReadString(byte[] body, ref int offset)
    {
        var length = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(offset));
        var text = Encoding.UTF8.GetString(body, offset + 2, length);
        offset += 2 + length;
        return text;
    }
}
