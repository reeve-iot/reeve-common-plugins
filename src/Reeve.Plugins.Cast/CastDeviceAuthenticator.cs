using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Reeve.Plugins.Cast.Protocol;
using HashAlgorithm = Reeve.Plugins.Cast.Protocol.HashAlgorithm;

namespace Reeve.Plugins.Cast;

internal abstract record CastDeviceAuthResult
{
    public sealed record Verified(string DeviceSubject, string DeviceKey) : CastDeviceAuthResult;

    public sealed record Rejected(string Reason) : CastDeviceAuthResult;
}

internal sealed class CastDeviceAuthenticator
{
    private const int NonceBytes = 16;
    private const int MinDeviceKeyBits = 2048;
    private const string GoogleRootsResource = "Reeve.Plugins.Cast.Certificates.google-cast-roots.pem";

    internal static readonly TimeSpan MaxTlsCertificateLifetime = TimeSpan.FromDays(4);

    private static readonly Lazy<CastDeviceAuthenticator> GoogleRoots = new(() => new(LoadGoogleRoots(), TimeProvider.System));

    private readonly X509Certificate2Collection roots;
    private readonly TimeProvider time;

    public CastDeviceAuthenticator(X509Certificate2Collection roots, TimeProvider time)
    {
        this.roots = roots;
        this.time = time;
    }

    public static CastDeviceAuthenticator Google => GoogleRoots.Value;

    public static byte[] NewNonce() => RandomNumberGenerator.GetBytes(NonceBytes);

    public static DeviceAuthMessage Challenge(byte[] nonce) => new()
    {
        Challenge = new AuthChallenge
        {
            SignatureAlgorithm = SignatureAlgorithm.RsassaPkcs1V15,
            SenderNonce = ByteString.CopyFrom(nonce),
            HashAlgorithm = HashAlgorithm.Sha256,
        },
    };

    private bool IsAcceptableTlsCertificate(X509Certificate2 certificate)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var notAfter = certificate.NotAfter.ToUniversalTime();
        return certificate.NotBefore.ToUniversalTime() <= now && now <= notAfter && notAfter <= now + MaxTlsCertificateLifetime;
    }

    public CastDeviceAuthResult Verify(DeviceAuthMessage reply, ReadOnlySpan<byte> nonce, X509Certificate2 tlsCertificate)
    {
        if (reply.Error is { } error)
            return new CastDeviceAuthResult.Rejected($"the device answered the challenge with {error.ErrorType}");

        if (reply.Response is not { } response)
            return new CastDeviceAuthResult.Rejected("the device sent no challenge response");

        if (!IsAcceptableTlsCertificate(tlsCertificate))
            return new CastDeviceAuthResult.Rejected(
                $"its TLS certificate is not current or stays valid for more than {MaxTlsCertificateLifetime.TotalDays} days");

        if (!response.SenderNonce.IsEmpty && !response.SenderNonce.Span.SequenceEqual(nonce))
            return new CastDeviceAuthResult.Rejected("the response answers a different challenge");

        if (Padding(response.SignatureAlgorithm) is not { } padding)
            return new CastDeviceAuthResult.Rejected($"unsupported signature algorithm {response.SignatureAlgorithm}");

        try
        {
            return VerifySignedSession(response, padding, tlsCertificate);
        }
        catch (CryptographicException ex)
        {
            return new CastDeviceAuthResult.Rejected($"its credentials cannot be read: {ex.Message}");
        }
    }

    private CastDeviceAuthResult VerifySignedSession(AuthResponse response, RSASignaturePadding padding, X509Certificate2 tlsCertificate)
    {
        using var deviceCertificate = X509CertificateLoader.LoadCertificate(response.ClientAuthCertificate.Span);
        if (deviceCertificate.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault() is not { } usage
            || !usage.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature))
            return new CastDeviceAuthResult.Rejected("its device certificate is not allowed to sign");

        if (ChainFailure(deviceCertificate, response) is { } chainFailure)
            return new CastDeviceAuthResult.Rejected(chainFailure);

        using var key = deviceCertificate.GetRSAPublicKey();
        if (key is null || key.KeySize < MinDeviceKeyBits)
            return new CastDeviceAuthResult.Rejected($"its device certificate has no RSA key of at least {MinDeviceKeyBits} bits");

        var signed = new byte[response.SenderNonce.Length + tlsCertificate.RawData.Length];
        response.SenderNonce.Span.CopyTo(signed);
        tlsCertificate.RawData.CopyTo(signed, response.SenderNonce.Length);

        var hash = response.HashAlgorithm == HashAlgorithm.Sha256 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA1;
        if (!key.VerifyData(signed, response.Signature.Span, hash, padding))
            return new CastDeviceAuthResult.Rejected("its signature does not cover this TLS session");

        return new CastDeviceAuthResult.Verified(
            deviceCertificate.Subject, Convert.ToHexString(SHA256.HashData(deviceCertificate.PublicKey.ExportSubjectPublicKeyInfo())));
    }

    private string? ChainFailure(X509Certificate2 deviceCertificate, AuthResponse response)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(roots);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.VerificationTime = time.GetUtcNow().UtcDateTime;

        var intermediates = new List<X509Certificate2>();
        try
        {
            foreach (var der in response.IntermediateCertificate)
                intermediates.Add(X509CertificateLoader.LoadCertificate(der.Span));
            chain.ChainPolicy.ExtraStore.AddRange(intermediates.ToArray());

            if (chain.Build(deviceCertificate))
                return null;

            var statuses = chain.ChainStatus.Select(s => s.Status.ToString()).Distinct();
            return $"its device certificate does not chain to a Google Cast root ({string.Join(", ", statuses)})";
        }
        catch (CryptographicException ex)
        {
            return $"its certificate chain cannot be read: {ex.Message}";
        }
        finally
        {
            foreach (var certificate in intermediates)
                certificate.Dispose();
        }
    }

    private static RSASignaturePadding? Padding(SignatureAlgorithm algorithm) => algorithm switch
    {
        SignatureAlgorithm.Unspecified or SignatureAlgorithm.RsassaPkcs1V15 => RSASignaturePadding.Pkcs1,
        SignatureAlgorithm.RsassaPss => RSASignaturePadding.Pss,
        _ => null,
    };

    private static X509Certificate2Collection LoadGoogleRoots()
    {
        using var stream = typeof(CastDeviceAuthenticator).Assembly.GetManifestResourceStream(GoogleRootsResource)
            ?? throw new InvalidOperationException($"The embedded resource {GoogleRootsResource} is missing.");
        using var reader = new StreamReader(stream);
        var collection = new X509Certificate2Collection();
        collection.ImportFromPem(reader.ReadToEnd());
        return collection;
    }
}
