using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Parameters;

namespace Reeve.Plugins.ESPHome;

internal sealed class NoiseCipherState : IDisposable
{
    internal const int TagLength = 16;

    private readonly ChaCha20Poly1305 aead;
    private ulong nonce;

    public NoiseCipherState(ReadOnlySpan<byte> key)
    {
        aead = new ChaCha20Poly1305(key);
    }

    public byte[] Encrypt(ReadOnlySpan<byte> associatedData, ReadOnlySpan<byte> plaintext)
    {
        var output = new byte[plaintext.Length + TagLength];
        aead.Encrypt(NextNonce(), plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length), associatedData);
        return output;
    }

    public byte[] Decrypt(ReadOnlySpan<byte> associatedData, ReadOnlySpan<byte> ciphertext)
    {
        if (ciphertext.Length < TagLength)
        {
            throw new AuthenticationTagMismatchException("Ciphertext is shorter than its authentication tag");
        }

        var plaintextLength = ciphertext.Length - TagLength;
        var output = new byte[plaintextLength];
        aead.Decrypt(NextNonce(), ciphertext[..plaintextLength], ciphertext[plaintextLength..], output, associatedData);
        return output;
    }

    private byte[] NextNonce()
    {
        if (nonce == ulong.MaxValue)
        {
            throw new CryptographicException("Noise nonce space exhausted");
        }

        var bytes = new byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(4), nonce++);
        return bytes;
    }

    public void Dispose() => aead.Dispose();
}

internal sealed class NoiseHandshake : IDisposable
{
    internal const string ProtocolName = "Noise_NNpsk0_25519_ChaChaPoly_SHA256";
    internal const int PskLength = 32;
    internal const int PublicKeyLength = 32;
    internal const int MessageLength = PublicKeyLength + NoiseCipherState.TagLength;

    internal static readonly byte[] Prologue = [.. Encoding.ASCII.GetBytes("NoiseAPIInit"), 0x00, 0x00];

    private readonly X25519PrivateKeyParameters ephemeral;
    private byte[] chainingKey;
    private byte[] handshakeHash;
    private NoiseCipherState? cipher;
    private byte[] psk;
    private bool message1Written;
    private bool complete;

    public NoiseHandshake(ReadOnlySpan<byte> psk, ReadOnlySpan<byte> ephemeralPrivateKey = default, byte[]? prologue = null)
    {
        if (psk.Length != PskLength)
        {
            throw new ArgumentException($"The pre-shared key must be {PskLength} bytes", nameof(psk));
        }

        this.psk = psk.ToArray();
        ephemeral = ephemeralPrivateKey.IsEmpty
            ? new X25519PrivateKeyParameters(RandomNumberGenerator.GetBytes(X25519PrivateKeyParameters.KeySize))
            : new X25519PrivateKeyParameters(ephemeralPrivateKey.ToArray());

        handshakeHash = SHA256.HashData(Encoding.ASCII.GetBytes(ProtocolName));
        chainingKey = (byte[])handshakeHash.Clone();
        MixHash(prologue ?? Prologue);
    }

    public byte[] WriteMessage1(ReadOnlySpan<byte> payload = default)
    {
        if (message1Written)
        {
            throw new InvalidOperationException("The first handshake message was already written");
        }

        message1Written = true;
        MixKeyAndHash(psk);
        var ephemeralPublic = ephemeral.GeneratePublicKey().GetEncoded();
        MixHash(ephemeralPublic);
        MixKey(ephemeralPublic);
        var ciphertext = EncryptAndHash(payload);
        return [.. ephemeralPublic, .. ciphertext];
    }

    public byte[] ReadMessage2(ReadOnlySpan<byte> message)
    {
        if (!message1Written || complete)
        {
            throw new InvalidOperationException("The second handshake message is not expected now");
        }

        if (message.Length < MessageLength)
        {
            throw new AuthenticationTagMismatchException($"The responder's handshake message is {message.Length} bytes, shorter than {MessageLength}");
        }

        var remoteEphemeral = message[..PublicKeyLength].ToArray();
        MixHash(remoteEphemeral);
        MixKey(remoteEphemeral);
        var shared = Agree(remoteEphemeral);
        MixKey(shared);
        CryptographicOperations.ZeroMemory(shared);
        var payload = DecryptAndHash(message[PublicKeyLength..]);
        complete = true;
        return payload;
    }

    public (NoiseCipherState Send, NoiseCipherState Receive) Split()
    {
        if (!complete)
        {
            throw new InvalidOperationException("The handshake has not completed");
        }

        var (k1, k2) = Hkdf2(chainingKey, []);
        try
        {
            return (new NoiseCipherState(k1), new NoiseCipherState(k2));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(k1);
            CryptographicOperations.ZeroMemory(k2);
        }
    }

    internal ReadOnlySpan<byte> HandshakeHash => handshakeHash;

    private byte[] Agree(byte[] remotePublic)
    {
        var agreement = new X25519Agreement();
        agreement.Init(ephemeral);
        var shared = new byte[agreement.AgreementSize];
        agreement.CalculateAgreement(new X25519PublicKeyParameters(remotePublic), shared, 0);
        return shared;
    }

    private void MixHash(ReadOnlySpan<byte> data)
    {
        handshakeHash = SHA256.HashData([.. handshakeHash, .. data]);
    }

    private void MixKey(ReadOnlySpan<byte> inputKeyMaterial)
    {
        var (ck, key) = Hkdf2(chainingKey, inputKeyMaterial);
        CryptographicOperations.ZeroMemory(chainingKey);
        chainingKey = ck;
        ReplaceCipher(key);
    }

    private void MixKeyAndHash(ReadOnlySpan<byte> inputKeyMaterial)
    {
        var tempKey = Hmac(chainingKey, inputKeyMaterial);
        var output1 = Hmac(tempKey, [0x01]);
        var output2 = Hmac(tempKey, [.. output1, 0x02]);
        var output3 = Hmac(tempKey, [.. output2, 0x03]);
        CryptographicOperations.ZeroMemory(tempKey);
        CryptographicOperations.ZeroMemory(chainingKey);
        chainingKey = output1;
        MixHash(output2);
        CryptographicOperations.ZeroMemory(output2);
        ReplaceCipher(output3);
    }

    private byte[] EncryptAndHash(ReadOnlySpan<byte> plaintext)
    {
        var ciphertext = cipher!.Encrypt(handshakeHash, plaintext);
        MixHash(ciphertext);
        return ciphertext;
    }

    private byte[] DecryptAndHash(ReadOnlySpan<byte> ciphertext)
    {
        var plaintext = cipher!.Decrypt(handshakeHash, ciphertext);
        MixHash(ciphertext);
        return plaintext;
    }

    private void ReplaceCipher(byte[] key)
    {
        cipher?.Dispose();
        cipher = new NoiseCipherState(key);
        CryptographicOperations.ZeroMemory(key);
    }

    private static (byte[] Output1, byte[] Output2) Hkdf2(ReadOnlySpan<byte> chainingKey, ReadOnlySpan<byte> inputKeyMaterial)
    {
        var tempKey = Hmac(chainingKey, inputKeyMaterial);
        var output1 = Hmac(tempKey, [0x01]);
        var output2 = Hmac(tempKey, [.. output1, 0x02]);
        CryptographicOperations.ZeroMemory(tempKey);
        return (output1, output2);
    }

    private static byte[] Hmac(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data) => HMACSHA256.HashData(key, data);

    public void Dispose()
    {
        cipher?.Dispose();
        CryptographicOperations.ZeroMemory(chainingKey);
        CryptographicOperations.ZeroMemory(psk);
        psk = [];
    }
}
