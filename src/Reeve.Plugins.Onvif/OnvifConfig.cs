using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Reeve.Plugins.Shared.Onvif;

namespace Reeve.Plugins.Onvif;

internal sealed record OnvifConfig(OnvifEndpoint Endpoint, string? Profile)
{
    public const string HostKey = "Host";
    public const string PortKey = "Port";
    public const string UsernameKey = "Username";
    public const string PasswordKey = "Password";
    public const string ProfileKey = "Profile";

    public const int DefaultPort = 80;

    public static bool TryRead(
        IReadOnlyDictionary<string, string> config,
        [NotNullWhen(true)] out OnvifConfig? result,
        out IReadOnlyList<string> errors)
    {
        result = null;
        var problems = new List<string>();
        var host = ReadHost(config, problems);
        var port = ReadPort(config, problems);
        var username = Trimmed(config, UsernameKey);
        var password = config.TryGetValue(PasswordKey, out var typed) && typed.Length > 0 ? typed : null;
        if ((username is null) != (password is null))
        {
            problems.Add($"{UsernameKey}: enter both the user name and the password, or neither.");
        }

        errors = problems;
        if (host is null || problems.Count > 0)
        {
            return false;
        }

        result = new OnvifConfig(new OnvifEndpoint(host, port, username, password), Trimmed(config, ProfileKey));
        return true;
    }

    private static string? ReadHost(IReadOnlyDictionary<string, string> config, List<string> problems)
    {
        var raw = Trimmed(config, HostKey);
        if (raw is null)
        {
            problems.Add($"{HostKey}: enter the address of the camera.");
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
            problems.Add($"{HostKey}: enter the address of the camera itself, not a multicast, broadcast or unspecified address.");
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

    private static int ReadPort(IReadOnlyDictionary<string, string> config, List<string> problems)
    {
        var raw = Trimmed(config, PortKey);
        if (raw is null)
        {
            return DefaultPort;
        }

        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535)
        {
            return port;
        }

        problems.Add($"{PortKey}: enter a port between 1 and 65535, or leave it empty for {DefaultPort}.");
        return DefaultPort;
    }

    private static string? Trimmed(IReadOnlyDictionary<string, string> config, string key)
        => config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
}
