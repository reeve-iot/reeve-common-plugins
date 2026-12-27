using System.Diagnostics.CodeAnalysis;

namespace Reeve.Plugins.UniFiProtect;

internal sealed record ProtectConfiguration(Uri BaseUri, string ApiKey, string? PinnedCertSha256)
{
    public const string ControllerUrlKey = "ControllerUrl";
    public const string ApiKeyKey = "ApiKey";
    public const string PinnedCertKey = "PinnedCertSha256";

    private const string ApiPath = "/proxy/protect/integration/v1/";

    public Uri ApiBase => new(BaseUri, ApiPath);

    public static string SnapshotPath(string cameraId) => $"{ApiPath}cameras/{cameraId}/snapshot";

    public Uri SocketUri(string stream) => new UriBuilder(new Uri(BaseUri, $"{ApiPath}subscribe/{stream}"))
    {
        Scheme = Uri.UriSchemeWss,
    }.Uri;

    public Uri OnConsole(Uri stream) => new UriBuilder(stream) { Host = BaseUri.Host }.Uri;

    public override string ToString() =>
        $"ProtectConfiguration {{ Console = {BaseUri.Authority}, Pinned = {PinnedCertSha256 is not null} }}";

    public static bool TryRead(
        IReadOnlyDictionary<string, string> config,
        [NotNullWhen(true)] out ProtectConfiguration? configuration,
        out IReadOnlyList<string> errors)
    {
        configuration = null;
        var problems = new List<string>();

        var baseUri = ReadConsoleUrl(Trimmed(config, ControllerUrlKey), problems);
        var apiKey = ReadApiKey(Trimmed(config, ApiKeyKey), problems);
        var pin = ReadPin(Trimmed(config, PinnedCertKey), problems);

        errors = problems;
        if (problems.Count > 0)
        {
            return false;
        }

        configuration = new ProtectConfiguration(baseUri!, apiKey!, pin);
        return true;
    }

    private static Uri? ReadConsoleUrl(string? raw, List<string> problems)
    {
        if (raw is null)
        {
            problems.Add($"{ControllerUrlKey}: enter the console's address, e.g. https://192.0.2.1");
            return null;
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            problems.Add($"{ControllerUrlKey}: enter an https address, e.g. https://192.0.2.1; "
                       + "the console serves Protect over https only.");
            return null;
        }

        if (uri.UserInfo.Length > 0 || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            problems.Add($"{ControllerUrlKey}: enter just the console's address, without a login, path or query.");
            return null;
        }

        if (uri.HostNameType == UriHostNameType.IPv4 && !IsWrittenAs(raw, uri.Host))
        {
            problems.Add($"{ControllerUrlKey}: this IP address can be read in more than one way. "
                       + "Write it as four decimal numbers without leading zeros, e.g. https://192.0.2.1");
            return null;
        }

        return uri;
    }

    private static bool IsWrittenAs(string raw, string host)
    {
        var authority = raw[(raw.IndexOf("://", StringComparison.Ordinal) + 3)..];
        return authority.StartsWith(host, StringComparison.Ordinal)
            && (authority.Length == host.Length || authority[host.Length] is ':' or '/');
    }

    private static string? ReadApiKey(string? raw, List<string> problems)
    {
        if (raw is null)
        {
            problems.Add($"{ApiKeyKey}: enter an API key of the console.");
            return null;
        }

        if (!raw.All(character => character is > ' ' and <= '~'))
        {
            problems.Add($"{ApiKeyKey}: the key holds a space, a line break or another character an API key cannot have. "
                       + "Copy it from the console again.");
            return null;
        }

        return raw;
    }

    private static string? ReadPin(string? raw, List<string> problems)
    {
        if (raw is null)
        {
            return null;
        }

        var hex = new string(raw.Where(character => character is not (':' or '-' or ' ')).ToArray());
        if (hex.Length != 64 || !hex.All(Uri.IsHexDigit))
        {
            problems.Add($"{PinnedCertKey}: enter the certificate's SHA-256 thumbprint as 64 hex digits, "
                       + "or leave it empty.");
            return null;
        }

        return hex.ToUpperInvariant();
    }

    private static string? Trimmed(IReadOnlyDictionary<string, string> config, string key)
        => config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
}
