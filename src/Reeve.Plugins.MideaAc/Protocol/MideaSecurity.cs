using System.Security.Cryptography;
using System.Text;

namespace Reeve.Plugins.MideaAc.Protocol;

internal static class MideaSecurity
{
    private const string SignKeyText = "xhdiwjnchekd4d512chdjx5d8e4c394D2D7S";

    private static readonly byte[] SignKeyBytes = Encoding.ASCII.GetBytes(SignKeyText);

    private static readonly byte[] CommandBodyKey = MD5.HashData(SignKeyBytes);

    public const int PacketSignatureLength = 16;

    public const int SessionKeyLength = 32;

    public const int HandshakeResponseLength = 64;

    public static byte[] EncryptCommandBody(ReadOnlySpan<byte> plaintext)
    {
        using var aes = Aes.Create();
        aes.Key = CommandBodyKey;
        return aes.EncryptEcb(plaintext, PaddingMode.PKCS7);
    }

    public static byte[] DecryptCommandBody(ReadOnlySpan<byte> ciphertext)
    {
        using var aes = Aes.Create();
        aes.Key = CommandBodyKey;
        return aes.DecryptEcb(ciphertext, PaddingMode.PKCS7);
    }

    public static byte[] SignPacket(ReadOnlySpan<byte> packetWithoutSignature)
    {
        var buffer = new byte[packetWithoutSignature.Length + SignKeyBytes.Length];
        packetWithoutSignature.CopyTo(buffer);
        SignKeyBytes.CopyTo(buffer.AsSpan(packetWithoutSignature.Length));
        return MD5.HashData(buffer);
    }

    public static bool VerifyPacketSignature(ReadOnlySpan<byte> packet)
    {
        if (packet.Length <= PacketSignatureLength)
        {
            return false;
        }

        var expected = SignPacket(packet[..^PacketSignatureLength]);
        return CryptographicOperations.FixedTimeEquals(expected, packet[^PacketSignatureLength..]);
    }

    public static byte[] EncryptSession(ReadOnlySpan<byte> sessionKey, ReadOnlySpan<byte> plaintext)
    {
        RequireSessionKey(sessionKey);
        RequireBlockAligned(plaintext.Length, nameof(plaintext));

        using var aes = Aes.Create();
        aes.Key = sessionKey.ToArray();
        return aes.EncryptCbc(plaintext, ZeroIv, PaddingMode.None);
    }

    public static byte[] DecryptSession(ReadOnlySpan<byte> sessionKey, ReadOnlySpan<byte> ciphertext)
    {
        RequireSessionKey(sessionKey);
        RequireBlockAligned(ciphertext.Length, nameof(ciphertext));

        using var aes = Aes.Create();
        aes.Key = sessionKey.ToArray();
        return aes.DecryptCbc(ciphertext, ZeroIv, PaddingMode.None);
    }

    public static byte[] DeriveSessionKey(ReadOnlySpan<byte> handshakeResponse, ReadOnlySpan<byte> key)
    {
        RequireSessionKey(key);

        if (handshakeResponse.Length != HandshakeResponseLength)
        {
            throw new MideaAuthenticationException(
                $"Handshake reply is {handshakeResponse.Length} bytes, expected {HandshakeResponseLength}. " +
                "A short reply is how this device says the token was rejected.");
        }

        byte[] plain;
        try
        {
            plain = DecryptSession(key, handshakeResponse[..SessionKeyLength]);
        }
        catch (CryptographicException ex)
        {
            throw new MideaAuthenticationException("Handshake reply could not be decrypted with the configured key.", ex);
        }

        var signature = SHA256.HashData(plain);
        if (!CryptographicOperations.FixedTimeEquals(signature, handshakeResponse[SessionKeyLength..]))
        {
            throw new MideaAuthenticationException(
                "Handshake signature does not match — the device rejected the token/key pair.");
        }

        var sessionKey = new byte[SessionKeyLength];
        for (var i = 0; i < SessionKeyLength; i++)
        {
            sessionKey[i] = (byte)(plain[i] ^ key[i]);
        }

        return sessionKey;
    }

    private static readonly byte[] ZeroIv = new byte[16];

    private static void RequireSessionKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != SessionKeyLength)
        {
            throw new ArgumentException(
                $"Session-layer key must be {SessionKeyLength} bytes (AES-256), got {key.Length}.", nameof(key));
        }
    }

    private static void RequireBlockAligned(int length, string paramName)
    {
        if (length == 0 || length % 16 != 0)
        {
            throw new ArgumentException(
                $"Session-layer data must be a non-zero multiple of the 16-byte AES block (got {length}). " +
                "Padding is applied by the 8370 layer, not by the cipher.",
                paramName);
        }
    }
}
