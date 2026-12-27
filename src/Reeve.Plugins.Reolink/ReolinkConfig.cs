using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Reeve.Plugins.Reolink;

internal sealed record ReolinkConfig(
    string Host,
    int Port,
    bool UseHttps,
    string? CertificateSha256,
    string Username,
    string Password,
    int RtspPort,
    string Stream)
{
    public const string HostKey = "Host";
    public const string PortKey = "Port";
    public const string UseHttpsKey = "UseHttps";
    public const string CertificateSha256Key = "CertificateSha256";
    public const string UsernameKey = "Username";
    public const string PasswordKey = "Password";
    public const string RtspPortKey = "RtspPort";
    public const string StreamKey = "Stream";

    public const string MainStream = "main";
    public const string SubStream = "sub";

    public const int DefaultHttpPort = 80;
    public const int DefaultHttpsPort = 443;
    public const int DefaultRtspPort = 554;

    public Uri ApiEndpoint => new UriBuilder(UseHttps ? "https" : "http", Host, Port, "/cgi-bin/api.cgi").Uri;

    public Uri StreamAddress(int channel) =>
        new UriBuilder("rtsp", Host, RtspPort,
            string.Create(CultureInfo.InvariantCulture, $"/Preview_{channel + 1:00}_{Stream}")).Uri;

    public override string ToString() =>
        $"ReolinkConfig {{ Host = {Host}, Port = {Port}, UseHttps = {UseHttps}, Username = {Username}, Stream = {Stream} }}";

    public static bool TryRead(
        IReadOnlyDictionary<string, string> config,
        [NotNullWhen(true)] out ReolinkConfig? result,
        out IReadOnlyList<string> errors)
    {
        result = null;
        var problems = new List<string>();

        var host = ReadHost(config, problems);

        var useHttps = ReadFlag(config, UseHttpsKey, problems);
        var port = ReadPort(config, PortKey, useHttps ? DefaultHttpsPort : DefaultHttpPort, problems);
        var rtspPort = ReadPort(config, RtspPortKey, DefaultRtspPort, problems);
        var thumbprint = ReadThumbprint(config, useHttps, problems);

        var username = Trimmed(config, UsernameKey);
        if (username is null)
        {
            problems.Add($"{UsernameKey}: enter the user name of an account on the device.");
        }

        var password = config.TryGetValue(PasswordKey, out var typed) && typed.Length > 0 ? typed : null;
        if (password is null)
        {
            problems.Add($"{PasswordKey}: enter the password of that account.");
        }

        var stream = Trimmed(config, StreamKey)?.ToLowerInvariant() ?? MainStream;
        if (stream is not (MainStream or SubStream))
        {
            problems.Add($"{StreamKey}: choose {MainStream} or {SubStream}.");
        }

        errors = problems;
        if (problems.Count > 0)
        {
            return false;
        }

        result = new ReolinkConfig(host!, port, useHttps, thumbprint, username!, password!, rtspPort, stream);
        return true;
    }

    private static string? ReadHost(IReadOnlyDictionary<string, string> config, List<string> problems)
    {
        var raw = Trimmed(config, HostKey);
        if (raw is null)
        {
            problems.Add($"{HostKey}: enter the address of the camera or recorder.");
            return null;
        }

        var bracketed = raw is ['[', .., ']'];
        var host = bracketed ? raw[1..^1] : raw;
        var kind = host.Contains('%') ? UriHostNameType.Unknown : Uri.CheckHostName(host);
        if (kind == UriHostNameType.Unknown || (bracketed && kind != UriHostNameType.IPv6))
        {
            problems.Add($"{HostKey}: enter just the address, e.g. 192.0.2.10, without http://, port or path.");
            return null;
        }

        if (kind != UriHostNameType.IPv6 && EndsInNumber(host)
            && !(IPAddress.TryParse(host, out var address) && address.ToString() == host))
        {
            problems.Add($"{HostKey}: write an IPv4 address as four numbers from 0 to 255 without leading zeros, e.g. 192.0.2.10; "
                       + "any other form can name a different address.");
            return null;
        }

        if (!IPAddress.TryParse(host, out var literal))
        {
            return host;
        }

        if (!NamesOneDevice(literal))
        {
            problems.Add($"{HostKey}: enter the address of the device itself, not a multicast, broadcast or unspecified address.");
            return null;
        }

        return literal.ToString();
    }

    private static bool NamesOneDevice(IPAddress literal)
    {
        var address = literal.IsIPv4MappedToIPv6 ? literal.MapToIPv4() : literal;
        return address.AddressFamily == AddressFamily.InterNetworkV6
            ? !address.IsIPv6Multicast && !address.Equals(IPAddress.IPv6Any)
            : address.GetAddressBytes()[0] is > 0 and < 224;
    }

    private static bool EndsInNumber(string host)
    {
        var last = host.TrimEnd('.').Split('.')[^1];
        return last.All(char.IsAsciiDigit) || last.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ReadFlag(IReadOnlyDictionary<string, string> config, string key, List<string> problems)
    {
        var raw = Trimmed(config, key);
        if (raw is null)
        {
            return false;
        }

        if (bool.TryParse(raw, out var value))
        {
            return value;
        }

        problems.Add($"{key}: choose true or false.");
        return false;
    }

    private static int ReadPort(IReadOnlyDictionary<string, string> config, string key, int fallback, List<string> problems)
    {
        var raw = Trimmed(config, key);
        if (raw is null)
        {
            return fallback;
        }

        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535)
        {
            return port;
        }

        problems.Add($"{key}: enter a port between 1 and 65535, or leave it empty for {fallback}.");
        return fallback;
    }

    private static string? ReadThumbprint(IReadOnlyDictionary<string, string> config, bool useHttps, List<string> problems)
    {
        var raw = Trimmed(config, CertificateSha256Key);
        if (raw is null)
        {
            return null;
        }

        if (!useHttps)
        {
            problems.Add($"{CertificateSha256Key}: a certificate fingerprint only applies with {UseHttpsKey} on; clear it or turn HTTPS on.");
            return null;
        }

        var hex = raw.Replace(":", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal);
        if (hex.Length != 64 || !hex.All(Uri.IsHexDigit))
        {
            problems.Add($"{CertificateSha256Key}: enter the SHA-256 fingerprint of the device certificate, 64 hexadecimal digits.");
            return null;
        }

        return hex.ToUpperInvariant();
    }

    private static string? Trimmed(IReadOnlyDictionary<string, string> config, string key)
        => config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
}
