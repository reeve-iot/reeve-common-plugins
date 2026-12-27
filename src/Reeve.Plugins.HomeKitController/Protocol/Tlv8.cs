namespace Reeve.Plugins.HomeKitController.Protocol;

internal static class TlvType
{
    public const byte Method = 0x00;
    public const byte Identifier = 0x01;
    public const byte Salt = 0x02;
    public const byte PublicKey = 0x03;
    public const byte Proof = 0x04;
    public const byte EncryptedData = 0x05;
    public const byte State = 0x06;
    public const byte Error = 0x07;
    public const byte RetryDelay = 0x08;
    public const byte Signature = 0x0A;
}

internal sealed class Tlv8
{
    private const int MaxFragment = 255;

    private readonly List<(byte Type, byte[] Value)> items = [];

    public Tlv8 Add(byte type, ReadOnlySpan<byte> value)
    {
        items.Add((type, value.ToArray()));
        return this;
    }

    public Tlv8 Add(byte type, byte value) => Add(type, [value]);

    public byte[]? Get(byte type)
    {
        foreach (var item in items)
        {
            if (item.Type == type)
            {
                return item.Value;
            }
        }

        return null;
    }

    public byte? GetByte(byte type) => Get(type) is { Length: 1 } value ? value[0] : null;

    public byte[] Require(byte type, string what) =>
        Get(type) ?? throw new HapProtocolException($"The accessory's pairing message carries no {what}.");

    public byte[] Encode()
    {
        using var stream = new MemoryStream();
        foreach (var (type, value) in items)
        {
            var offset = 0;
            do
            {
                var length = Math.Min(MaxFragment, value.Length - offset);
                stream.WriteByte(type);
                stream.WriteByte((byte)length);
                stream.Write(value, offset, length);
                offset += length;
            }
            while (offset < value.Length);
        }

        return stream.ToArray();
    }

    public static Tlv8 Decode(ReadOnlySpan<byte> data)
    {
        var result = new Tlv8();
        var position = 0;
        byte? openType = null;
        var open = new MemoryStream();
        var previousLength = 0;

        while (position < data.Length)
        {
            if (data.Length - position < 2)
            {
                throw new HapProtocolException("A pairing message ends inside a TLV header.");
            }

            var type = data[position];
            int length = data[position + 1];
            position += 2;
            if (data.Length - position < length)
            {
                throw new HapProtocolException("A pairing message ends inside a TLV value.");
            }

            var continues = openType == type && previousLength == MaxFragment;
            if (!continues && openType is { } finished)
            {
                result.items.Add((finished, open.ToArray()));
                open = new MemoryStream();
            }

            open.Write(data.Slice(position, length));
            openType = type;
            previousLength = length;
            position += length;
        }

        if (openType is { } last)
        {
            result.items.Add((last, open.ToArray()));
        }

        return result;
    }
}
