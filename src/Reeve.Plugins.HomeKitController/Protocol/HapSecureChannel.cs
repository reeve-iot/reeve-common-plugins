using System.Buffers.Binary;

namespace Reeve.Plugins.HomeKitController.Protocol;

internal sealed class HapSecureChannel(byte[] writeKey, byte[] readKey)
{
    public const int MaxFramePayload = 1024;
    private const int LengthSize = 2;

    private ulong writeCounter;
    private ulong readCounter;

    public byte[] Encrypt(ReadOnlySpan<byte> plaintext)
    {
        using var output = new MemoryStream();
        var offset = 0;
        Span<byte> header = stackalloc byte[LengthSize];
        do
        {
            var length = Math.Min(MaxFramePayload, plaintext.Length - offset);
            BinaryPrimitives.WriteUInt16LittleEndian(header, (ushort)length);
            var sealedFrame = HapCrypto.Seal(writeKey, HapCrypto.CounterNonce(writeCounter++), plaintext.Slice(offset, length), header);
            output.Write(header);
            output.Write(sealedFrame);
            offset += length;
        }
        while (offset < plaintext.Length);

        return output.ToArray();
    }

    public bool TryDecrypt(ReadOnlySpan<byte> buffer, out byte[] plaintext, out int consumed)
    {
        plaintext = [];
        consumed = 0;
        if (buffer.Length < LengthSize)
        {
            return false;
        }

        var header = buffer[..LengthSize];
        int length = BinaryPrimitives.ReadUInt16LittleEndian(header);
        if (length > MaxFramePayload)
        {
            throw new HapProtocolException("The accessory sent an encrypted frame larger than 1024 bytes.");
        }

        var frameSize = LengthSize + length + HapCrypto.TagSize;
        if (buffer.Length < frameSize)
        {
            return false;
        }

        plaintext = HapCrypto.Open(readKey, HapCrypto.CounterNonce(readCounter++), buffer[LengthSize..frameSize], header);
        consumed = frameSize;
        return true;
    }
}
