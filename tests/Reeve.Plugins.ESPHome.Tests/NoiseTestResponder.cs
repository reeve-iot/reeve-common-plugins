using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Math.EC.Rfc7748;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class NoiseTestResponder
{
    private static readonly byte[] ProtocolName = Encoding.ASCII.GetBytes("Noise_NNpsk0_25519_ChaChaPoly_SHA256");

    private readonly byte[] psk;
    private readonly byte[] ephemeralPrivate;
    private byte[] h;
    private byte[] ck;
    private byte[]? k;
    private ulong n;
    private byte[]? remoteEphemeral;

    public NoiseTestResponder(byte[] psk, byte[] prologue, byte[]? ephemeralPrivate = null)
    {
        this.psk = psk;
        this.ephemeralPrivate = ephemeralPrivate ?? RandomNumberGenerator.GetBytes(32);
        h = SHA256.HashData(ProtocolName);
        ck = h;
        h = SHA256.HashData([.. h, .. prologue]);
    }

    public byte[] ReadMessage1(ReadOnlySpan<byte> message)
    {
        var psk3 = HKDF.DeriveKey(HashAlgorithmName.SHA256, psk, 96, ck, []);
        ck = psk3[..32];
        h = SHA256.HashData([.. h, .. psk3.AsSpan(32, 32)]);
        SetKey(psk3[64..]);

        remoteEphemeral = message[..32].ToArray();
        h = SHA256.HashData([.. h, .. remoteEphemeral]);
        MixKey(remoteEphemeral);

        var ciphertext = message[32..].ToArray();
        var plaintext = Open(h, ciphertext);
        h = SHA256.HashData([.. h, .. ciphertext]);
        return plaintext;
    }

    public byte[] WriteMessage2()
    {
        var ephemeralPublic = new byte[32];
        X25519.ScalarMultBase(ephemeralPrivate, 0, ephemeralPublic, 0);
        h = SHA256.HashData([.. h, .. ephemeralPublic]);
        MixKey(ephemeralPublic);

        var shared = new byte[32];
        X25519.ScalarMult(ephemeralPrivate, 0, remoteEphemeral!, 0, shared, 0);
        MixKey(shared);

        var ciphertext = Seal(h, []);
        h = SHA256.HashData([.. h, .. ciphertext]);
        return [.. ephemeralPublic, .. ciphertext];
    }

    public (TestCipher Receive, TestCipher Send) Split()
    {
        var keys = HKDF.DeriveKey(HashAlgorithmName.SHA256, [], 64, ck, []);
        return (new TestCipher(keys[..32]), new TestCipher(keys[32..]));
    }

    private void MixKey(byte[] inputKeyMaterial)
    {
        var keys = HKDF.DeriveKey(HashAlgorithmName.SHA256, inputKeyMaterial, 64, ck, []);
        ck = keys[..32];
        SetKey(keys[32..]);
    }

    private void SetKey(byte[] key)
    {
        k = key;
        n = 0;
    }

    private byte[] Seal(byte[] ad, byte[] plaintext) => TestCipher.Seal(k!, n++, ad, plaintext);

    private byte[] Open(byte[] ad, byte[] ciphertext) => TestCipher.Open(k!, n++, ad, ciphertext);

    public sealed class TestCipher(byte[] key)
    {
        private ulong nonce;

        public byte[] Seal(byte[] plaintext) => Seal(key, nonce++, [], plaintext);

        public byte[] Open(byte[] ciphertext) => Open(key, nonce++, [], ciphertext);

        public static byte[] Seal(byte[] key, ulong counter, byte[] ad, byte[] plaintext)
        {
            using var aead = new ChaCha20Poly1305(key);
            var output = new byte[plaintext.Length + 16];
            aead.Encrypt(Nonce(counter), plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length), ad);
            return output;
        }

        public static byte[] Open(byte[] key, ulong counter, byte[] ad, byte[] ciphertext)
        {
            using var aead = new ChaCha20Poly1305(key);
            var output = new byte[ciphertext.Length - 16];
            aead.Decrypt(Nonce(counter), ciphertext.AsSpan(0, output.Length), ciphertext.AsSpan(output.Length), output, ad);
            return output;
        }

        private static byte[] Nonce(ulong counter)
        {
            var nonce = new byte[12];
            BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4), counter);
            return nonce;
        }
    }
}
