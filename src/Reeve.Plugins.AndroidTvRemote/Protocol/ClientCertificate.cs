using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Reeve.Plugins.AndroidTvRemote.Protocol;

internal static class ClientCertificate
{
    private static readonly DateTimeOffset ValidFrom = new(2010, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ValidTo = new(2049, 12, 31, 0, 0, 0, TimeSpan.Zero);

    public static string Create()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Reeve", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(ValidFrom, ValidTo);
        return Convert.ToBase64String(certificate.Export(X509ContentType.Pkcs12));
    }

    public static X509Certificate2? TryRead(string? stored)
    {
        if (stored is null) return null;
        try
        {
            var certificate = X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(stored), null);
            if (certificate is { HasPrivateKey: true } && certificate.GetRSAPublicKey() is not null) return certificate;
            certificate.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return null;
        }
    }
}
