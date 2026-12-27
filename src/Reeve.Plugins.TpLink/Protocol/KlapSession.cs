using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.TpLink.Protocol;

internal sealed class KlapSession
{
    private const int SignatureLength = 32;
    private const int KeyLength = 16;
    private const int SigningKeyLength = 28;
    private const int VectorPrefixLength = 12;

    private readonly byte[] key;
    private readonly byte[] signingKey;
    private readonly byte[] vectorPrefix;

    public KlapSession(string cookie, ReadOnlySpan<byte> localSeed, ReadOnlySpan<byte> remoteSeed, ReadOnlySpan<byte> secret)
    {
        Cookie = cookie;
        key = Derive("lsk"u8, localSeed, remoteSeed, secret)[..KeyLength];
        signingKey = Derive("ldk"u8, localSeed, remoteSeed, secret)[..SigningKeyLength];
        var vector = Derive("iv"u8, localSeed, remoteSeed, secret);
        vectorPrefix = vector[..VectorPrefixLength];
        Number = BinaryPrimitives.ReadInt32BigEndian(vector.AsSpan(vector.Length - sizeof(int)));
    }

    public string Cookie { get; }

    public int Number { get; private set; }

    public byte[] Seal(JsonObject message)
    {
        Number = unchecked(Number + 1);
        using var aes = CreateAes();
        var cipher = aes.EncryptCbc(TpLinkJson.Bytes(message), Vector());
        return [.. Sign(cipher), .. cipher];
    }

    public JsonObject Open(byte[] reply)
    {
        if (reply.Length <= SignatureLength
            || !CryptographicOperations.FixedTimeEquals(Sign(reply.AsSpan(SignatureLength)), reply.AsSpan(0, SignatureLength)))
        {
            throw new TpLinkDamagedReplyException("The device's answer does not carry the signature of this session.");
        }

        try
        {
            using var aes = CreateAes();
            return TpLinkJson.Parse(aes.DecryptCbc(reply.AsSpan(SignatureLength), Vector()));
        }
        catch (CryptographicException ex)
        {
            throw new TpLinkDamagedReplyException("The device's answer could not be decrypted.", ex);
        }
    }

    private Aes CreateAes()
    {
        var aes = Aes.Create();
        aes.Key = key;
        return aes;
    }

    private byte[] Vector() => [.. vectorPrefix, .. NumberBytes()];

    private byte[] Sign(ReadOnlySpan<byte> cipher) => SHA256.HashData([.. signingKey, .. NumberBytes(), .. cipher]);

    private byte[] NumberBytes()
    {
        var bytes = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(bytes, Number);
        return bytes;
    }

    private static byte[] Derive(ReadOnlySpan<byte> label, ReadOnlySpan<byte> localSeed, ReadOnlySpan<byte> remoteSeed, ReadOnlySpan<byte> secret) =>
        SHA256.HashData([.. label, .. localSeed, .. remoteSeed, .. secret]);
}
