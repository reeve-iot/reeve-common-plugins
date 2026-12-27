using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace Reeve.Plugins.HomeKitController.Protocol;

internal sealed class HapSrpClient
{
    public const int GroupSize = 384;

    private const string ModulusHex =
        "0FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E08" +
        "8A67CC74020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B" +
        "302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9" +
        "A637ED6B0BFF5CB6F406B7EDEE386BFB5A899FA5AE9F24117C4B1FE6" +
        "49286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8" +
        "FD24CF5F83655D23DCA3AD961C62F356208552BB9ED529077096966D" +
        "670C354E4ABC9804F1746C08CA18217C32905E462E36CE3BE39E772C" +
        "180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF695581718" +
        "3995497CEA956AE515D2261898FA051015728E5A8AAAC42DAD33170D" +
        "04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7D" +
        "B3970F85A6E1E4C7ABF5AE8CDB0933D71E8C94E04A25619DCEE3D226" +
        "1AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200C" +
        "BBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFC" +
        "E0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF";

    private static readonly BigInteger Modulus = BigInteger.Parse(ModulusHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    private static readonly BigInteger Generator = new(5);

    private readonly byte[] identity;
    private readonly byte[] password;
    private readonly BigInteger privateKey;
    private byte[]? sessionKey;
    private byte[]? clientProof;

    public HapSrpClient(string identity, string password, ReadOnlySpan<byte> privateKey)
    {
        this.identity = Encoding.UTF8.GetBytes(identity);
        this.password = Encoding.UTF8.GetBytes(password);
        this.privateKey = new BigInteger(privateKey, isUnsigned: true, isBigEndian: true);
        PublicKey = Pad(BigInteger.ModPow(Generator, this.privateKey, Modulus));
    }

    public HapSrpClient(string identity, string password)
        : this(identity, password, RandomNumberGenerator.GetBytes(32))
    {
    }

    public byte[] PublicKey { get; }

    public byte[] SessionKey => sessionKey ?? throw new InvalidOperationException("The SRP exchange has not produced a session key yet.");

    public byte[] ComputeProof(ReadOnlySpan<byte> salt, ReadOnlySpan<byte> serverPublicKey)
    {
        var serverPublic = new BigInteger(serverPublicKey, isUnsigned: true, isBigEndian: true);
        if (serverPublic.IsZero || (serverPublic % Modulus).IsZero)
        {
            throw new HapProtocolException("The accessory sent an invalid SRP public key.");
        }

        var paddedServerPublic = Pad(serverPublic);
        var multiplier = Number(Hash(Pad(Modulus), Pad(Generator)));
        var scramble = Number(Hash(PublicKey, paddedServerPublic));
        var secret = Number(Hash(salt.ToArray(), Hash(identity, ":"u8.ToArray(), password)));

        var verifierTerm = multiplier * BigInteger.ModPow(Generator, secret, Modulus) % Modulus;
        var baseValue = ((serverPublic - verifierTerm) % Modulus + Modulus) % Modulus;
        var premaster = BigInteger.ModPow(baseValue, privateKey + scramble * secret, Modulus);

        sessionKey = Hash(Pad(premaster));

        var modulusHash = Hash(Pad(Modulus));
        var generatorHash = Hash(Generator.ToByteArray(isUnsigned: true, isBigEndian: true));
        var group = new byte[modulusHash.Length];
        for (var i = 0; i < group.Length; i++)
        {
            group[i] = (byte)(modulusHash[i] ^ generatorHash[i]);
        }

        clientProof = Hash(group, Hash(identity), salt.ToArray(), PublicKey, paddedServerPublic, sessionKey);
        return clientProof;
    }

    public bool VerifyServerProof(ReadOnlySpan<byte> serverProof)
    {
        if (clientProof is null || sessionKey is null)
        {
            throw new InvalidOperationException("The client proof must be computed before the accessory's proof is checked.");
        }

        var expected = Hash(PublicKey, clientProof, sessionKey);
        return CryptographicOperations.FixedTimeEquals(expected, serverProof);
    }

    private static byte[] Pad(BigInteger value)
    {
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (bytes.Length >= GroupSize)
        {
            return bytes;
        }

        var padded = new byte[GroupSize];
        bytes.CopyTo(padded, GroupSize - bytes.Length);
        return padded;
    }

    private static BigInteger Number(byte[] bytes) => new(bytes, isUnsigned: true, isBigEndian: true);

    private static byte[] Hash(params byte[][] parts) => SHA512.HashData(HapCrypto.Concat(parts));
}
