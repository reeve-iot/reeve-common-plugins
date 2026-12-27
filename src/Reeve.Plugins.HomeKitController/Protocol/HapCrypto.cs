using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Math.EC.Rfc7748;
using Org.BouncyCastle.Math.EC.Rfc8032;

namespace Reeve.Plugins.HomeKitController.Protocol;

internal static class HapCrypto
{
    public const int KeySize = 32;
    public const int TagSize = 16;
    public const int SignatureSize = 64;

    public static byte[] DeriveKey(ReadOnlySpan<byte> secret, string salt, string info) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA512, secret.ToArray(), KeySize, Encoding.ASCII.GetBytes(salt), Encoding.ASCII.GetBytes(info));

    public static byte[] Seal(byte[] key, string nonceLabel, ReadOnlySpan<byte> plaintext) =>
        Seal(key, LabelNonce(nonceLabel), plaintext, default);

    public static byte[] Open(byte[] key, string nonceLabel, ReadOnlySpan<byte> sealedData) =>
        Open(key, LabelNonce(nonceLabel), sealedData, default);

    public static byte[] Seal(byte[] key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        var output = new byte[plaintext.Length + TagSize];
        using var cipher = new ChaCha20Poly1305(key);
        cipher.Encrypt(nonce, plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length), associatedData);
        return output;
    }

    public static byte[] Open(byte[] key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> associatedData)
    {
        if (sealedData.Length < TagSize)
        {
            throw new HapProtocolException("An encrypted message from the accessory is shorter than its authentication tag.");
        }

        var plaintext = new byte[sealedData.Length - TagSize];
        using var cipher = new ChaCha20Poly1305(key);
        try
        {
            cipher.Decrypt(nonce, sealedData[..plaintext.Length], sealedData[plaintext.Length..], plaintext, associatedData);
        }
        catch (CryptographicException ex)
        {
            throw new HapProtocolException("An encrypted message from the accessory failed its authentication check.", ex);
        }

        return plaintext;
    }

    public static byte[] CounterNonce(ulong counter)
    {
        var nonce = new byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4), counter);
        return nonce;
    }

    private static byte[] LabelNonce(string label)
    {
        var nonce = new byte[12];
        Encoding.ASCII.GetBytes(label, nonce.AsSpan(4));
        return nonce;
    }

    public static (byte[] PrivateKey, byte[] PublicKey) GenerateSigningKey()
    {
        var privateKey = RandomNumberGenerator.GetBytes(Ed25519.SecretKeySize);
        var publicKey = new byte[Ed25519.PublicKeySize];
        Ed25519.GeneratePublicKey(privateKey, 0, publicKey, 0);
        return (privateKey, publicKey);
    }

    public static byte[] Sign(byte[] privateKey, byte[] message)
    {
        var signature = new byte[SignatureSize];
        Ed25519.Sign(privateKey, 0, message, 0, message.Length, signature, 0);
        return signature;
    }

    public static bool Verify(byte[] publicKey, byte[] message, byte[] signature) =>
        publicKey.Length == Ed25519.PublicKeySize
        && signature.Length == SignatureSize
        && Ed25519.Verify(signature, 0, publicKey, 0, message, 0, message.Length);

    public static (byte[] PrivateKey, byte[] PublicKey) GenerateExchangeKey()
    {
        var privateKey = RandomNumberGenerator.GetBytes(X25519.ScalarSize);
        var publicKey = new byte[X25519.PointSize];
        X25519.GeneratePublicKey(privateKey, 0, publicKey, 0);
        return (privateKey, publicKey);
    }

    public static byte[] Agree(byte[] privateKey, byte[] peerPublicKey)
    {
        if (peerPublicKey.Length != X25519.PointSize)
        {
            throw new HapProtocolException("The accessory's session key has the wrong length.");
        }

        var secret = new byte[X25519.PointSize];
        if (!X25519.CalculateAgreement(privateKey, 0, peerPublicKey, 0, secret, 0))
        {
            throw new HapProtocolException("The accessory's session key is not a valid Curve25519 point.");
        }

        return secret;
    }

    public static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(part => part.Length)];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }

        return result;
    }
}
