using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Reeve.Plugins.BambuLab;

internal static class BambuLabConfigKeys
{
    public const string Host = "Host";
    public const string Port = "Port";
    public const string Serial = "Serial";
    public const string AccessCode = "AccessCode";
    public const string CertificateSha256 = "CertificateSha256";
    public const string Name = "Name";
}

internal sealed record BambuLabConfig(
    string Host, int Port, string Serial, string AccessCode, string? CertificateSha256, string Name)
{
    public const int DefaultPort = 8883;

    public string LeaseResourceId => $"bambu:{Serial}";

    public string Endpoint =>
        $"{(Host.Contains(':') ? $"[{Host}]" : Host)}:{Port.ToString(CultureInfo.InvariantCulture)}";

    public override string ToString() => $"{nameof(BambuLabConfig)} {{ {Serial} at {Endpoint} }}";

    public static BambuLabConfig Parse(IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var host = ParseHost(Read(values, BambuLabConfigKeys.Host));
        var serial = ParseSerial(Read(values, BambuLabConfigKeys.Serial));
        var accessCode = Read(values, BambuLabConfigKeys.AccessCode)
            ?? throw new ArgumentException("Set the access code shown on the printer's screen.");
        var name = Read(values, BambuLabConfigKeys.Name) ?? $"Bambu Lab {serial}";

        return new BambuLabConfig(
            host,
            ParsePort(Read(values, BambuLabConfigKeys.Port)),
            serial,
            accessCode,
            ParseFingerprint(Read(values, BambuLabConfigKeys.CertificateSha256)),
            name);
    }

    internal static string FormatFingerprint(string hex) =>
        string.Join(':', Enumerable.Range(0, hex.Length / 2).Select(i => hex.Substring(i * 2, 2)));

    private static string? Read(IReadOnlyDictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static string ParseHost(string? value)
    {
        if (value is null)
        {
            throw new ArgumentException("Set the printer's address.");
        }

        if (value.Contains(':'))
        {
            return ParseIpv6(value);
        }

        if (Uri.CheckHostName(value) == UriHostNameType.Unknown)
        {
            throw new ArgumentException(
                "The printer's address must be a host name or an IP address, without a scheme, a port or a path.");
        }

        if (IPAddress.TryParse(value, out var address)
                ? address.ToString() != value
                : value.TrimEnd('.').Split('.')[^1].All(char.IsAsciiDigit))
        {
            throw new ArgumentException(
                "The printer's IPv4 address must be written as four plain decimal numbers, such as 192.0.2.10.");
        }

        if (address is not null)
        {
            RefuseSharedAddress(address);
        }

        return value;
    }

    private static void RefuseSharedAddress(IPAddress address)
    {
        var plain = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        var multicast = plain.IsIPv6Multicast
                        || (plain.AddressFamily == AddressFamily.InterNetwork && plain.GetAddressBytes()[0] is >= 224 and <= 239);
        if (multicast || plain.Equals(IPAddress.Any) || plain.Equals(IPAddress.IPv6Any) || plain.Equals(IPAddress.Broadcast))
        {
            throw new ArgumentException(
                "The printer's address must be the address of one device, not a multicast, broadcast or unspecified address.");
        }
    }

    private static string ParseIpv6(string value)
    {
        var bare = value.StartsWith('[') && value.EndsWith(']') ? value[1..^1] : value;
        if (bare.AsSpan().IndexOfAny("[]%") >= 0 || !IPAddress.TryParse(bare, out var address))
        {
            throw new ArgumentException(
                "The printer's address must be a host name or an IP address, without a scheme, a port, a path or a zone.");
        }

        RefuseSharedAddress(address);
        return address.ToString();
    }

    private static int ParsePort(string? value)
    {
        if (value is null)
        {
            return DefaultPort;
        }

        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        {
            throw new ArgumentException("The MQTT port must be a number from 1 to 65535.");
        }

        return port;
    }

    private static string ParseSerial(string? value)
    {
        if (value is null)
        {
            throw new ArgumentException("Set the printer's serial number.");
        }

        var serial = value.ToUpperInvariant();
        if (serial.Length is < 8 or > 32 || !serial.All(char.IsAsciiLetterOrDigit))
        {
            throw new ArgumentException("The serial number must be 8 to 32 letters and digits.");
        }

        return serial;
    }

    private static string? ParseFingerprint(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var hex = value.Replace(":", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .ToUpperInvariant();
        if (hex.Length != 64 || !hex.All(char.IsAsciiHexDigit))
        {
            throw new ArgumentException(
                "The certificate fingerprint must be a SHA-256 fingerprint: 64 hexadecimal digits, with or without colons.");
        }

        return hex;
    }
}
