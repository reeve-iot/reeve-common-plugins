using System.Text;

namespace Reeve.Plugins.AndroidTvRemote.Simulator;

public readonly record struct TvField(int Number, ulong Value, byte[]? Bytes)
{
    public IReadOnlyList<TvField> Inner => TvBytes.Read(Bytes ?? throw new InvalidDataException($"Field {Number} holds no message."));

    public string Text => Encoding.UTF8.GetString(Bytes ?? throw new InvalidDataException($"Field {Number} holds no text."));
}

public static class TvBytes
{
    public static byte[] Number(int field, ulong value) => [.. Varint((ulong)field << 3), .. Varint(value)];

    public static byte[] Block(int field, params byte[][] parts)
    {
        var body = Join(parts);
        return [.. Varint(((ulong)field << 3) | 2), .. Varint((ulong)body.Length), .. body];
    }

    public static byte[] Text(int field, string value) => Block(field, Encoding.UTF8.GetBytes(value));

    public static byte[] Join(params byte[][] parts) => [.. parts.SelectMany(part => part)];

    public static byte[] Framed(byte[] message) => [.. Varint((ulong)message.Length), .. message];

    public static byte[] Varint(ulong value)
    {
        var bytes = new List<byte>();
        for (; value > 0x7F; value >>= 7) bytes.Add((byte)((value & 0x7F) | 0x80));
        bytes.Add((byte)value);
        return [.. bytes];
    }

    public static IReadOnlyList<TvField> Read(byte[] message)
    {
        var fields = new List<TvField>();
        var at = 0;
        while (at < message.Length)
        {
            var tag = Take(message, ref at);
            var number = (int)(tag >> 3);
            switch (tag & 7)
            {
                case 0:
                    fields.Add(new TvField(number, Take(message, ref at), null));
                    break;
                case 2:
                    var length = (int)Take(message, ref at);
                    if (length < 0 || length > message.Length - at) throw new InvalidDataException($"Field {number} is cut off.");
                    fields.Add(new TvField(number, 0, message[at..(at + length)]));
                    at += length;
                    break;
                default:
                    throw new InvalidDataException($"Field {number} has the unknown wire type {tag & 7}.");
            }
        }

        return fields;
    }

    public static async Task<byte[]> ReceiveAsync(Stream stream, CancellationToken cancellationToken)
    {
        var length = 0;
        var one = new byte[1];
        for (var shift = 0; ; shift += 7)
        {
            await stream.ReadExactlyAsync(one, cancellationToken);
            length |= (one[0] & 0x7F) << shift;
            if (one[0] < 0x80) break;
        }

        var message = new byte[length];
        await stream.ReadExactlyAsync(message, cancellationToken);
        return message;
    }

    private static ulong Take(byte[] message, ref int at)
    {
        ulong value = 0;
        for (var shift = 0; at < message.Length; shift += 7)
        {
            var next = message[at++];
            value |= (ulong)(next & 0x7F) << shift;
            if (next < 0x80) return value;
        }

        throw new InvalidDataException("A number is cut off.");
    }
}
