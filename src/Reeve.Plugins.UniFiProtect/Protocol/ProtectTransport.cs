using System.Net.Http;
using System.Security.Authentication;

namespace Reeve.Plugins.UniFiProtect.Protocol;

internal static class ProtectTransport
{
    public static string? CertificateRefusal(Exception failure, string console, bool pinned)
    {
        if (!RejectedCertificate(failure))
        {
            return null;
        }

        return pinned
            ? $"The certificate of the console at {console} does not match the pinned SHA-256. Check the "
              + "'Pinned cert SHA-256' setting; the certificate changes when the console is reset or renews it."
            : $"The certificate of the console at {console} is not trusted. Enter its SHA-256 in the "
              + "'Pinned cert SHA-256' setting, or give the console a certificate that Reeve trusts.";
    }

    public static string Cause(HttpRequestException failure) => failure.HttpRequestError switch
    {
        HttpRequestError.NameResolutionError => "its name cannot be resolved.",
        HttpRequestError.ConnectionError => "the connection was refused or there is no route to it.",
        HttpRequestError.SecureConnectionError => "no TLS connection could be set up.",
        HttpRequestError.ConfigurationLimitExceeded => "the answer is larger than the plugin accepts.",
        HttpRequestError.ProxyTunnelError => "Reeve could not connect to it: it may be off, or its address may be wrong.",
        _ => "the connection failed.",
    };

    private static bool RejectedCertificate(Exception? failure)
    {
        for (; failure is not null; failure = failure.InnerException)
        {
            if (failure is AuthenticationException
                && failure.Message.Contains("remote certificate", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
