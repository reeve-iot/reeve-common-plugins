using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Reeve.Plugins.AndroidTvRemote.Protocol;

internal static class TvIdentity
{
    public static string FingerprintOf(X509Certificate2 certificate) => certificate.GetCertHashString(HashAlgorithmName.SHA256);

    public static string? NameOf(X509Certificate2 certificate) =>
        Parts(certificate) is [.., { Length: > 0 } name, _] parts && parts.Length > 2 ? name : null;

    public static string DeviceIdOf(X509Certificate2 certificate) =>
        AddressOf(certificate) is { } address ? $"androidtv-{address}" : $"androidtv-{FingerprintOf(certificate)[..16].ToLowerInvariant()}";

    private static string? AddressOf(X509Certificate2 certificate)
    {
        var last = Parts(certificate)[^1].Replace(":", "", StringComparison.Ordinal);
        if (last.Length != 12 || !PhysicalAddress.TryParse(last, out var address)) return null;
        var bytes = address.GetAddressBytes();
        return Array.TrueForAll(bytes, b => b == 0) || Array.TrueForAll(bytes, b => b == 0xFF) ? null : Convert.ToHexStringLower(bytes);
    }

    private static string[] Parts(X509Certificate2 certificate) =>
        certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false).Split('/', StringSplitOptions.TrimEntries);
}
