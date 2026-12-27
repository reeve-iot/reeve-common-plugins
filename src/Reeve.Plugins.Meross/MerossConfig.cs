using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.Meross;

internal sealed record MerossConfig(string Host, string Key, TimeSpan PollInterval, string? FriendlyName)
{
    public const string HostKey = "Host";
    public const string KeyKey = "Key";
    public const string PollIntervalKey = "PollIntervalSeconds";
    public const string FriendlyNameKey = "FriendlyName";

    public const int DefaultPollIntervalSeconds = 30;
    public const int MinPollIntervalSeconds = 10;
    public const int MaxPollIntervalSeconds = 86_400;

    public static MerossConfig Parse(IReadOnlyDictionary<string, string> config, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(config);

        var host = Read(config, HostKey)
            ?? throw new ArgumentException("Set Host to the device's IP address or host name.");
        ValidateHost(host);

        return new MerossConfig(
            host,
            config.TryGetValue(KeyKey, out var key) ? key ?? string.Empty : string.Empty,
            ParsePollInterval(Read(config, PollIntervalKey), logger),
            Read(config, FriendlyNameKey));
    }

    public override string ToString() => $"{Host}, every {PollInterval.TotalSeconds:0} s";

    private static string? Read(IReadOnlyDictionary<string, string> config, string key) =>
        config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static void ValidateHost(string host)
    {
        var (name, port) = SplitPort(host);

        if (host.Any(c => char.IsWhiteSpace(c) || c is '/' or '\\' or '@' or '?' or '#')
            || !IsPort(port)
            || !Uri.TryCreate($"{Uri.UriSchemeHttp}://{host}/config", UriKind.Absolute, out var uri)
            || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
        {
            throw new ArgumentException(
                "Host must be an IP address or a host name, with an optional port (192.0.2.20 or plug.example:8080), without a scheme or a path. An IPv6 address stands in square brackets.");
        }

        if (ReadsAsIpv4(uri) && !(IPAddress.TryParse(name, out var address) && address.ToString() == name))
        {
            throw new ArgumentException(
                "Host looks like an IPv4 address but is not four decimal numbers from 0 to 255 without leading zeros.");
        }

        if (IPAddress.TryParse(uri.IdnHost, out var target) && !IsUnicast(target))
        {
            throw new ArgumentException("Host must be the address of one device, not an unspecified, multicast or broadcast address.");
        }
    }

    private static bool IsUnicast(IPAddress address)
    {
        var plain = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return plain.AddressFamily == AddressFamily.InterNetwork
            ? plain.GetAddressBytes()[0] is > 0 and < 224
            : !plain.IsIPv6Multicast && !plain.Equals(IPAddress.IPv6Any);
    }

    private static (string Name, string? Port) SplitPort(string host)
    {
        var colon = host.LastIndexOf(':');
        return colon < 0 || colon < host.LastIndexOf(']')
            ? (host, null)
            : (host[..colon], host[(colon + 1)..]);
    }

    private static bool IsPort(string? port) =>
        port is null
        || (int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is > 0 and <= 65535);

    private static bool ReadsAsIpv4(Uri uri) =>
        uri.HostNameType == UriHostNameType.IPv4
        || (uri.HostNameType == UriHostNameType.Dns && uri.IdnHost.TrimEnd('.').Split('.')[^1].All(char.IsAsciiDigit));

    private static TimeSpan ParsePollInterval(string? text, ILogger logger)
    {
        if (text is null)
        {
            return TimeSpan.FromSeconds(DefaultPollIntervalSeconds);
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds is <= 0 or > MaxPollIntervalSeconds)
        {
            throw new ArgumentException(
                $"PollIntervalSeconds must be a whole number of seconds from {MinPollIntervalSeconds} to {MaxPollIntervalSeconds}.");
        }

        if (seconds < MinPollIntervalSeconds)
        {
            logger.LogWarning(
                "PollIntervalSeconds {Requested} is below the minimum; using {Minimum} s.", seconds, MinPollIntervalSeconds);
            seconds = MinPollIntervalSeconds;
        }

        return TimeSpan.FromSeconds(seconds);
    }
}
