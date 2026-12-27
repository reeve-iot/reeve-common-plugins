// This file is derived from crypto/srp.py of aiohomekit (https://github.com/Jc2k/aiohomekit).
// It was changed: translated to C#, reduced to the client side, and extended with checks of the
// accessory's public key and of the drawn private keys.
//
// Copyright 2019 aiohomekit team
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//    http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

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

    private const int MaxDraws = 32;

    private static readonly BigInteger Modulus = BigInteger.Parse(ModulusHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    private static readonly BigInteger Generator = new(5);

    private readonly byte[] identity;
    private readonly byte[] password;
    private readonly Func<byte[]> drawPrivateKey;
    private byte[]? publicKey;
    private byte[]? sessionKey;
    private byte[]? clientProof;

    public HapSrpClient(string identity, string password, Func<byte[]> drawPrivateKey)
    {
        this.identity = Encoding.UTF8.GetBytes(identity);
        this.password = Encoding.UTF8.GetBytes(password);
        this.drawPrivateKey = drawPrivateKey;
    }

    public HapSrpClient(string identity, string password)
        : this(identity, password, () => RandomNumberGenerator.GetBytes(32))
    {
    }

    public byte[] PublicKey => publicKey ?? throw new InvalidOperationException("The SRP exchange has not produced a public key yet.");

    public byte[] SessionKey => sessionKey ?? throw new InvalidOperationException("The SRP exchange has not produced a session key yet.");

    public byte[] ComputeProof(ReadOnlySpan<byte> salt, ReadOnlySpan<byte> serverPublicKey)
    {
        var serverPublic = new BigInteger(serverPublicKey, isUnsigned: true, isBigEndian: true);
        if (serverPublicKey.Length > GroupSize || (serverPublic % Modulus).IsZero)
        {
            throw new HapProtocolException("The accessory sent an invalid SRP public key.");
        }

        var paddedServerPublic = Pad(serverPublic);
        var multiplier = Number(Hash(Pad(Modulus), Pad(Generator)));
        var secret = Number(Hash(salt.ToArray(), Hash(identity, ":"u8.ToArray(), password)));
        var verifierTerm = multiplier * BigInteger.ModPow(Generator, secret, Modulus) % Modulus;
        var baseValue = ((serverPublic - verifierTerm) % Modulus + Modulus) % Modulus;

        if (baseValue.IsZero || baseValue.IsOne || baseValue == Modulus - BigInteger.One)
        {
            throw new HapProtocolException("The accessory sent an invalid SRP public key.");
        }

        (publicKey, var premaster) = Agree(baseValue, secret, paddedServerPublic);
        sessionKey = Hash(premaster);

        var modulusHash = Hash(Pad(Modulus));
        var generatorHash = Hash(Generator.ToByteArray(isUnsigned: true, isBigEndian: true));
        var group = new byte[modulusHash.Length];
        for (var i = 0; i < group.Length; i++)
        {
            group[i] = (byte)(modulusHash[i] ^ generatorHash[i]);
        }

        clientProof = Hash(group, Hash(identity), salt.ToArray(), publicKey, paddedServerPublic, sessionKey);
        return clientProof;
    }

    private (byte[] OwnPublic, byte[] Premaster) Agree(BigInteger baseValue, BigInteger secret, byte[] paddedServerPublic)
    {
        for (var draw = 0; draw < MaxDraws; draw++)
        {
            var privateKey = Number(drawPrivateKey());
            var ownPublic = Pad(BigInteger.ModPow(Generator, privateKey, Modulus));
            var scramble = Number(Hash(ownPublic, paddedServerPublic));
            var premaster = Pad(BigInteger.ModPow(baseValue, privateKey + scramble * secret, Modulus));
            if (!HasLeadingZero(ownPublic) && !HasLeadingZero(premaster))
            {
                return (ownPublic, premaster);
            }
        }

        throw new HapProtocolException("No usable SRP key could be agreed with the accessory; pairing was abandoned.");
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

    private static bool HasLeadingZero(byte[] number) => number[0] == 0;

    private static byte[] Pad(BigInteger value)
    {
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        var padded = new byte[GroupSize];
        bytes.CopyTo(padded, GroupSize - bytes.Length);
        return padded;
    }

    private static BigInteger Number(byte[] bytes) => new(bytes, isUnsigned: true, isBigEndian: true);

    private static byte[] Hash(params byte[][] parts) => SHA512.HashData(HapCrypto.Concat(parts));
}
