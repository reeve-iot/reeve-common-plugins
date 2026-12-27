using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.Broadlink;

internal sealed class BroadlinkConfig
{
    public const string HostKey = "Host";
    public const string PortKey = "Port";
    public const string PollIntervalKey = "PollIntervalSeconds";

    public const int DefaultPort = 80;
    public const int MinPollSeconds = 5;
    public const int MaxPollSeconds = 120;

    public required IPAddress Address { get; init; }

    public required int Port { get; init; }

    public TimeSpan? PollInterval { get; init; }

    public IPEndPoint EndPoint => new(Address, Port);

    public string LeaseResourceId => $"{Address}:{Port.ToString(CultureInfo.InvariantCulture)}";

    public static BroadlinkConfig Parse(IReadOnlyDictionary<string, string> config, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new BroadlinkConfig
        {
            Address = ParseAddress(Value(config, HostKey)),
            Port = ParsePort(Value(config, PortKey)),
            PollInterval = ParsePollInterval(Value(config, PollIntervalKey), logger),
        };
    }

    private static string? Value(IReadOnlyDictionary<string, string> config, string key) =>
        config.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw) ? raw.Trim() : null;

    private static IPAddress ParseAddress(string? raw)
    {
        if (raw is null)
        {
            throw new ArgumentException("Host is required: enter the IPv4 address of the Broadlink device.");
        }

        var parts = raw.Split('.');
        if (parts.Length != 4)
        {
            throw new ArgumentException(
                "Host is not an IPv4 address: expected four dot-separated numbers, such as 192.0.2.33.");
        }

        var octets = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            var part = parts[i];
            if (part.Length is 0 or > 3 || !part.All(char.IsAsciiDigit))
            {
                throw new ArgumentException($"Host is not an IPv4 address: part {i + 1} is not a number.");
            }

            if (part.Length > 1 && part[0] == '0')
            {
                throw new ArgumentException(
                    $"Host is not accepted: part {i + 1} has a leading zero, which some parsers read as octal. Write it without padding.");
            }

            var value = int.Parse(part, CultureInfo.InvariantCulture);
            if (value > 255)
            {
                throw new ArgumentException($"Host is not an IPv4 address: part {i + 1} is above 255.");
            }

            octets[i] = (byte)value;
        }

        if (octets[0] is 0 or >= 224)
        {
            throw new ArgumentException(
                "Host is not the address of one device: addresses that start with 0 or with 224 and above are reserved, multicast or broadcast.");
        }

        return new IPAddress(octets);
    }

    private static int ParsePort(string? raw)
    {
        if (raw is null)
        {
            return DefaultPort;
        }

        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        {
            throw new ArgumentException("Port must be a whole number from 1 to 65535.");
        }

        return port;
    }

    private static TimeSpan? ParsePollInterval(string? raw, ILogger logger)
    {
        if (raw is null)
        {
            return null;
        }

        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            throw new ArgumentException("PollIntervalSeconds must be a whole number of seconds.");
        }

        if (seconds > MaxPollSeconds)
        {
            throw new ArgumentException(
                $"PollIntervalSeconds must be at most {MaxPollSeconds}: some devices restart when they hear nothing for two minutes.");
        }

        if (seconds < MinPollSeconds)
        {
            logger.LogWarning(
                "PollIntervalSeconds {Configured} is below the minimum; using {Minimum} s.", seconds, MinPollSeconds);
            seconds = MinPollSeconds;
        }

        return TimeSpan.FromSeconds(seconds);
    }
}
