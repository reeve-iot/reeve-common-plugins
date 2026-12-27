using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.HomeKitController;

internal sealed record HomeKitConfig(string Host, int? Port, TimeSpan PollInterval)
{
    public const string HostField = "Host";
    public const string PortField = "Port";
    public const string PollIntervalField = "PollIntervalSeconds";
    public const int DefaultPollSeconds = 60;
    public const int MinimumPollSeconds = 10;
    public const int MaximumPollSeconds = 3600;

    public static HomeKitConfig Parse(IReadOnlyDictionary<string, string> config, ILogger logger)
    {
        var host = Value(config, HostField)
            ?? throw new ArgumentException("Set the accessory's IP address or host name.");
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            throw new ArgumentException("The accessory address must be an IP address or a host name, without a scheme, path or port.");
        }

        if (LooksLikeIpv4(host) && (!IPAddress.TryParse(host, out var address) || address.ToString() != host))
        {
            throw new ArgumentException("The accessory address reads as an IPv4 address but is not in plain dotted decimal form.");
        }

        int? port = null;
        if (Value(config, PortField) is { } portText)
        {
            if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed is < 1 or > 65535)
            {
                throw new ArgumentException("The port must be a number between 1 and 65535, or empty to look it up over mDNS.");
            }

            port = parsed;
        }

        var pollSeconds = DefaultPollSeconds;
        if (Value(config, PollIntervalField) is { } pollText)
        {
            if (!int.TryParse(pollText, NumberStyles.None, CultureInfo.InvariantCulture, out pollSeconds))
            {
                throw new ArgumentException("The poll interval must be a whole number of seconds.");
            }

            if (pollSeconds > MaximumPollSeconds)
            {
                throw new ArgumentException($"The poll interval must be at most {MaximumPollSeconds} seconds.");
            }

            if (pollSeconds < MinimumPollSeconds)
            {
                logger.LogWarning(
                    "The poll interval of {Configured} s is below the minimum; using {Minimum} s.", pollSeconds, MinimumPollSeconds);
                pollSeconds = MinimumPollSeconds;
            }
        }

        return new HomeKitConfig(host, port, TimeSpan.FromSeconds(pollSeconds));
    }

    private static bool LooksLikeIpv4(string host) => host.All(character => char.IsAsciiDigit(character) || character == '.');

    private static string? Value(IReadOnlyDictionary<string, string> config, string name) =>
        config.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
}
