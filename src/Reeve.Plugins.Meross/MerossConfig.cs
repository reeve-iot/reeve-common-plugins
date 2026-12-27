using System.Globalization;
using System.Net;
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
        if (host.Any(c => char.IsWhiteSpace(c) || c is '/' or '@' or '?' or '#')
            || !Uri.TryCreate($"{Uri.UriSchemeHttp}://{host}/config", UriKind.Absolute, out var uri)
            || string.IsNullOrEmpty(uri.Host))
        {
            throw new ArgumentException(
                "Host must be an IP address or a host name, with an optional port (192.0.2.20 or plug.example:8080), without a scheme or a path.");
        }

        var name = host.StartsWith('[') ? host : host.Split(':')[0];
        if (name.All(c => char.IsAsciiDigit(c) || c == '.')
            && !(IPAddress.TryParse(name, out var address) && address.ToString() == name))
        {
            throw new ArgumentException(
                "Host looks like an IPv4 address but is not four decimal numbers from 0 to 255 without leading zeros.");
        }
    }

    private static TimeSpan ParsePollInterval(string? text, ILogger logger)
    {
        if (text is null)
        {
            return TimeSpan.FromSeconds(DefaultPollIntervalSeconds);
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds <= 0)
        {
            throw new ArgumentException("PollIntervalSeconds must be a positive whole number of seconds.");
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
