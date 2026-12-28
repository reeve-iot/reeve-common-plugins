using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Reeve.Plugins.Cast.Protocol;
using HashAlgorithm = Reeve.Plugins.Cast.Protocol.HashAlgorithm;

namespace Reeve.Plugins.Cast.Tests;

internal sealed class CastTestPki
{
    public static CastTestPki Default { get; } = new(HashAlgorithmName.SHA256);

    private readonly RSA deviceKey;

    public CastTestPki(
        HashAlgorithmName chainHash,
        X509KeyUsageFlags deviceKeyUsage = X509KeyUsageFlags.DigitalSignature,
        int deviceKeyBits = 2048)
    {
        var now = DateTimeOffset.UtcNow;

        using var rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest("CN=Test Cast Root CA", rootKey, chainHash, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        Root = rootRequest.Create(rootRequest.SubjectName, Signer(rootKey, chainHash), now.AddYears(-1), now.AddYears(10), [0])
            .CopyWithPrivateKey(rootKey);

        using var intermediateKey = RSA.Create(2048);
        var intermediateRequest = new CertificateRequest("CN=Test Cast ICA", intermediateKey, chainHash, RSASignaturePadding.Pkcs1);
        intermediateRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        intermediateRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var intermediatePublic = intermediateRequest.Create(
            Root.SubjectName, Signer(rootKey, chainHash), now.AddYears(-1), now.AddYears(5), [1]);
        Intermediate = intermediatePublic.CopyWithPrivateKey(intermediateKey);

        (deviceKey, Device) = NewDevice(Intermediate, chainHash, deviceKeyUsage, deviceKeyBits);
    }

    private CastTestPki(CastTestPki issuer)
    {
        Root = issuer.Root;
        Intermediate = issuer.Intermediate;
        (deviceKey, Device) = NewDevice(Intermediate, HashAlgorithmName.SHA256, X509KeyUsageFlags.DigitalSignature, 2048);
    }

    public CastTestPki AnotherDevice() => new(this);

    private static (RSA Key, X509Certificate2 Certificate) NewDevice(
        X509Certificate2 issuer, HashAlgorithmName chainHash, X509KeyUsageFlags deviceKeyUsage, int deviceKeyBits)
    {
        var now = DateTimeOffset.UtcNow;
        var deviceKey = RSA.Create(deviceKeyBits);
        var deviceRequest = new CertificateRequest("CN=test-cast-device", deviceKey, chainHash, RSASignaturePadding.Pkcs1);
        deviceRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        deviceRequest.CertificateExtensions.Add(new X509KeyUsageExtension(deviceKeyUsage, true));
        using var issuerKey = issuer.GetRSAPrivateKey()!;
        return (deviceKey, deviceRequest.Create(
            issuer.SubjectName, Signer(issuerKey, chainHash), now.AddYears(-1), now.AddYears(2), [2]));
    }

    public X509Certificate2 Root { get; }

    public X509Certificate2 Intermediate { get; }

    public X509Certificate2 Device { get; }

    public CastDeviceAuthenticator Authenticator(TimeProvider? time = null) =>
        new(new X509Certificate2Collection(Root), time ?? TimeProvider.System);

    public static X509Certificate2 TlsCertificate(TimeSpan validFor, TimeSpan? issuedAgo = null)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=cast-tls", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now - (issuedAgo ?? TimeSpan.FromHours(1)), now + validFor);
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), password: null);
    }

    public DeviceAuthMessage Respond(
        ReadOnlySpan<byte> echoedNonce, X509Certificate2 tlsCertificate, HashAlgorithm hash = HashAlgorithm.Sha256)
    {
        var signed = echoedNonce.ToArray().Concat(tlsCertificate.RawData).ToArray();
        var hashName = hash == HashAlgorithm.Sha256 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA1;
        return new DeviceAuthMessage
        {
            Response = new AuthResponse
            {
                Signature = ByteString.CopyFrom(deviceKey.SignData(signed, hashName, RSASignaturePadding.Pkcs1)),
                ClientAuthCertificate = ByteString.CopyFrom(Device.RawData),
                IntermediateCertificate = { ByteString.CopyFrom(Intermediate.RawData) },
                SignatureAlgorithm = SignatureAlgorithm.RsassaPkcs1V15,
                SenderNonce = ByteString.CopyFrom(echoedNonce),
                HashAlgorithm = hash,
            },
        };
    }

    private static X509SignatureGenerator Signer(RSA key, HashAlgorithmName hash) =>
        hash == HashAlgorithmName.SHA1 ? new Sha1RsaSigner(key) : X509SignatureGenerator.CreateForRSA(key, RSASignaturePadding.Pkcs1);

    private sealed class Sha1RsaSigner(RSA key) : X509SignatureGenerator
    {
        private static readonly byte[] Sha1WithRsaAlgorithmIdentifier =
            [0x30, 0x0D, 0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x01, 0x05, 0x05, 0x00];

        public override byte[] GetSignatureAlgorithmIdentifier(HashAlgorithmName hashAlgorithm) =>
            Sha1WithRsaAlgorithmIdentifier;

        public override byte[] SignData(byte[] data, HashAlgorithmName hashAlgorithm) =>
            key.SignData(data, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1);

        protected override PublicKey BuildPublicKey() => new(key);
    }
}
