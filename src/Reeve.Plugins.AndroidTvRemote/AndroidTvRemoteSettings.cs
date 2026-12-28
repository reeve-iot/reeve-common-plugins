using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Reeve.Plugins.AndroidTvRemote.Protocol;

namespace Reeve.Plugins.AndroidTvRemote;

internal sealed partial record TvApp(string Name, string? Package, string? Link)
{
    private const int LongestLink = 2048;

    public string Target => Link ?? $"market://launch?id={Package}";

    public static bool IsPackage(string text) => PackagePattern().IsMatch(text);

    public static bool IsLink(string text) =>
        text.Length <= LongestLink && text.Contains(':', StringComparison.Ordinal) && !text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
        && Uri.TryCreate(text, UriKind.Absolute, out var uri) && !uri.IsFile;

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex PackagePattern();
}

internal sealed record AndroidTvRemoteSettings(
    string Host, string DeviceId, string Name, string? Model, X509Certificate2 Certificate, string TvFingerprint, bool ReadsCurrentApp,
    IReadOnlyList<TvApp> Apps)
{
    public const string HostKey = "host";
    public const string CurrentAppKey = "currentApp";
    public const string AppsKey = "apps";
    public const string DeviceIdKey = "deviceId";
    public const string NameKey = "name";
    public const string ModelKey = "model";
    public const string CertificateKey = "certificate";
    public const string TvFingerprintKey = "tvFingerprint";

    public const string DefaultName = "Android TV";

    private const int MostApps = 200;
    private const string PairAgain = "Edit the instance and pair the TV.";

    public TvPairing Pairing => new(Host, Certificate, TvFingerprint, ReadsCurrentApp);

    public static string? HostProblem(string? value)
    {
        const string wrong = "The address of the TV is missing or is not a host name or IP address.";
        const string ambiguous = "The address of the TV is ambiguous. Write an IPv4 address as four plain decimal numbers, such as 192.0.2.20.";
        if (string.IsNullOrWhiteSpace(value)) return wrong;
        if (IPAddress.TryParse(value, out var address))
        {
            if (value.StartsWith('[')) return wrong;
            if (address.AddressFamily is AddressFamily.InterNetwork && address.ToString() != value) return ambiguous;
            return IsOneDevice(address) ? null : "The address of the TV is a multicast, broadcast or unspecified address, which no single TV has.";
        }

        if (value.TrimEnd('.').Split('.')[^1] is { Length: > 0 } last && char.IsAsciiDigit(last[0])) return ambiguous;
        return Uri.CheckHostName(value) is UriHostNameType.Dns ? null : wrong;
    }

    private static bool IsOneDevice(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.AddressFamily is AddressFamily.InterNetworkV6
            ? !address.IsIPv6Multicast && !address.Equals(IPAddress.IPv6Any)
            : address.GetAddressBytes()[0] is > 0 and < 224;
    }

    public static IReadOnlyList<TvApp>? ReadApps(string? text, out string? error)
    {
        var apps = new List<TvApp>();
        var lines = (text ?? "").Split('\n', StringSplitOptions.TrimEntries);
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Length == 0) continue;
            if (ReadApp(lines[i]) is not { } app)
            {
                error = $"Line {i + 1} of the apps is not \"Name = package\", \"Name = link\" or \"Name = package link\".";
                return null;
            }

            if (apps.Exists(known => string.Equals(known.Name, app.Name, StringComparison.OrdinalIgnoreCase)))
            {
                error = $"Line {i + 1} of the apps repeats a name.";
                return null;
            }

            apps.Add(app);
        }

        error = apps.Count > MostApps ? $"The list holds more than {MostApps} apps." : null;
        return error is null ? apps : null;
    }

    private static TvApp? ReadApp(string line)
    {
        var parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
        if (parts is not [{ Length: > 0 and <= 100 } name, var targets]) return null;
        return targets.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) switch
        {
            [var only] when TvApp.IsPackage(only) => new TvApp(name, only, null),
            [var only] when TvApp.IsLink(only) => new TvApp(name, null, only),
            [var package, var link] when TvApp.IsPackage(package) && TvApp.IsLink(link) => new TvApp(name, package, link),
            _ => null,
        };
    }

    public static bool ReadsApp(string? value) => !bool.TryParse(value, out var wanted) || wanted;

    public static bool TryParse(IReadOnlyDictionary<string, string> config, out AndroidTvRemoteSettings? settings, out string? error)
    {
        settings = null;
        error = HostProblem(Text(config, HostKey));
        if (error is not null) return false;
        if (ReadApps(Text(config, AppsKey), out error) is not { } apps) return false;
        if (Text(config, DeviceIdKey) is not { } deviceId || Text(config, TvFingerprintKey) is not { } fingerprint)
        {
            error = $"The identity of the TV is missing. {PairAgain}";
            return false;
        }

        if (ClientCertificate.TryRead(Text(config, CertificateKey)) is not { } certificate)
        {
            error = $"The pairing is missing or damaged. {PairAgain}";
            return false;
        }

        settings = new AndroidTvRemoteSettings(
            Text(config, HostKey)!, deviceId, Text(config, NameKey) ?? DefaultName, Text(config, ModelKey), certificate, fingerprint,
            ReadsApp(Text(config, CurrentAppKey)), apps);
        return true;
    }

    private static string? Text(IReadOnlyDictionary<string, string> config, string key) =>
        config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
}
