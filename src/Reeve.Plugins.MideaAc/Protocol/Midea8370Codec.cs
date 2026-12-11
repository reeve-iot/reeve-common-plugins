using System.Security.Cryptography;

namespace Reeve.Plugins.MideaAc.Protocol;

internal static class Midea8370MessageType
{
    public const byte HandshakeRequest = 0x00;
    public const byte HandshakeResponse = 0x01;
    public const byte EncryptedResponse = 0x03;
    public const byte EncryptedRequest = 0x06;

    public const byte Error = 0x0F;
}

internal enum Midea8370DecodeStatus
{
    Ok,

    NeedMoreData,

    Invalid,
}

internal static class Midea8370Codec
{
    public const int HeaderLength = 6;

    public const int CorrelationLength = 2;

    private const int SignatureLength = 32;

    public static byte[] Encode(
        ReadOnlySpan<byte> payload,
        byte messageType,
        ushort correlation,
        ReadOnlySpan<byte> sessionKey)
    {
        var encrypted = IsEncrypted(messageType);

        var padding = 0;
        var declaredSize = payload.Length;

        if (encrypted)
        {
            padding = (16 - ((payload.Length + CorrelationLength) % 16)) % 16;

            declaredSize = payload.Length + padding + SignatureLength;
        }

        var header = new byte[HeaderLength];
        header[0] = 0x83;
        header[1] = 0x70;
        header[2] = (byte)((declaredSize >> 8) & 0xFF);
        header[3] = (byte)(declaredSize & 0xFF);
        header[4] = 0x20;
        header[5] = (byte)((padding << 4) | (messageType & 0x0F));

        var body = new byte[CorrelationLength + payload.Length + padding];
        body[0] = (byte)((correlation >> 8) & 0xFF);
        body[1] = (byte)(correlation & 0xFF);
        payload.CopyTo(body.AsSpan(CorrelationLength));
        if (padding > 0)
        {
            RandomNumberGenerator.Fill(body.AsSpan(CorrelationLength + payload.Length, padding));
        }

        if (!encrypted)
        {
            return [.. header, .. body];
        }

        var signature = SignatureOf(header, body);
        var ciphertext = MideaSecurity.EncryptSession(sessionKey, body);

        return [.. header, .. ciphertext, .. signature];
    }

    public static Midea8370DecodeStatus TryDecode(
        ReadOnlySpan<byte> buffer,
        ReadOnlySpan<byte> sessionKey,
        out Midea8370Message message,
        out int consumed,
        out string? error)
    {
        message = default;
        consumed = 0;
        error = null;

        if (buffer.Length < HeaderLength)
        {
            return Midea8370DecodeStatus.NeedMoreData;
        }

        if (buffer[0] != 0x83 || buffer[1] != 0x70)
        {
            error = $"Envelope does not start with 8370 (got {buffer[0]:x2}{buffer[1]:x2}).";
            return Midea8370DecodeStatus.Invalid;
        }

        if (buffer[4] != 0x20)
        {
            error = $"Envelope byte 4 is 0x{buffer[4]:x2}, expected 0x20.";
            return Midea8370DecodeStatus.Invalid;
        }

        var total = ((buffer[2] << 8) | buffer[3]) + 8;
        if (total <= HeaderLength)
        {
            error = $"Envelope declares a total length of {total} bytes, which cannot hold a header.";
            return Midea8370DecodeStatus.Invalid;
        }

        if (buffer.Length < total)
        {
            return Midea8370DecodeStatus.NeedMoreData;
        }

        var header = buffer[..HeaderLength];
        var body = buffer[HeaderLength..total];
        var padding = buffer[5] >> 4;
        var messageType = (byte)(buffer[5] & 0x0F);

        byte[] plaintext;

        if (IsEncrypted(messageType))
        {
            if (!TryDecryptBody(header, body, sessionKey, out plaintext, out error))
            {
                return Midea8370DecodeStatus.Invalid;
            }
        }
        else
        {
            plaintext = body.ToArray();
            padding = 0;
        }

        if (plaintext.Length < CorrelationLength + padding)
        {
            error = $"Envelope plaintext is {plaintext.Length} bytes, too short for its declared padding.";
            return Midea8370DecodeStatus.Invalid;
        }

        var correlation = (ushort)((plaintext[0] << 8) | plaintext[1]);
        var payload = plaintext[CorrelationLength..(plaintext.Length - padding)];

        message = new Midea8370Message(messageType, correlation, payload);
        consumed = total;
        return Midea8370DecodeStatus.Ok;
    }

    private static bool TryDecryptBody(
        ReadOnlySpan<byte> header,
        ReadOnlySpan<byte> body,
        ReadOnlySpan<byte> sessionKey,
        out byte[] plaintext,
        out string? error)
    {
        plaintext = [];

        if (body.Length < SignatureLength + 16)
        {
            error = $"Encrypted envelope body is {body.Length} bytes, too short to hold a signature and a block.";
            return false;
        }

        var ciphertext = body[..^SignatureLength];
        var signature = body[^SignatureLength..];

        try
        {
            plaintext = MideaSecurity.DecryptSession(sessionKey, ciphertext);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            error = $"Envelope body could not be decrypted: {ex.Message}";
            return false;
        }

        if (!CryptographicOperations.FixedTimeEquals(SignatureOf(header, plaintext), signature))
        {
            error = "Envelope signature does not verify.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool IsEncrypted(byte messageType) =>
        messageType is Midea8370MessageType.EncryptedRequest or Midea8370MessageType.EncryptedResponse;

    private static byte[] SignatureOf(ReadOnlySpan<byte> header, ReadOnlySpan<byte> plaintextBody)
    {
        var buffer = new byte[header.Length + plaintextBody.Length];
        header.CopyTo(buffer);
        plaintextBody.CopyTo(buffer.AsSpan(header.Length));
        return SHA256.HashData(buffer);
    }
}

internal readonly record struct Midea8370Message(byte MessageType, ushort Correlation, byte[] Payload);
