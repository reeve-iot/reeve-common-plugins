using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.Nut;

internal static class NutConfigKeys
{
    public const string Host = "host";
    public const string Port = "port";
    public const string UpsName = "upsName";
    public const string PollIntervalSeconds = "pollIntervalSeconds";
    public const string NominalPowerWatts = "nominalPowerWatts";
}

internal sealed record NutConfig(string Host, int Port, string UpsName, TimeSpan PollInterval, int? NominalPowerWatts)
{
    public const int DefaultPort = 3493;
    public const int DefaultPollSeconds = 10;
    public const int MinPollSeconds = 2;

    public string SourceId => $"{UpsName}@{Host}:{Port}";

    public string ConnectHost => IPAddress.TryParse(Host, out var address) ? address.ToString() : Host;

    public string Endpoint => ConnectHost.Contains(':') ? $"[{ConnectHost}]:{Port}" : $"{ConnectHost}:{Port}";

    public string LeaseResourceId => $"nut:{Host}:{Port}/{UpsName}";

    public static NutConfig Parse(IReadOnlyDictionary<string, string> config, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var port = ParsePort(Get(config, NutConfigKeys.Port));
        var host = ParseHost(Get(config, NutConfigKeys.Host), port, logger);
        var upsName = ParseUpsName(Get(config, NutConfigKeys.UpsName));
        var poll = ParsePollInterval(Get(config, NutConfigKeys.PollIntervalSeconds), logger);
        var nominal = ParseNominalPower(Get(config, NutConfigKeys.NominalPowerWatts));

        return new NutConfig(host, port, upsName, poll, nominal);
    }

    private static string? Get(IReadOnlyDictionary<string, string> config, string name)
    {
        foreach (var (k, v) in config)
        {
            if (string.Equals(k, name, StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
            }
        }

        return null;
    }

    private static string ParseHost(string? raw, int port, ILogger? logger)
    {
        if (raw is null)
        {
            throw new ArgumentException($"{NutConfigKeys.Host} is required — the upsd server's host name or address.");
        }

        if (raw.StartsWith('[') || raw.Contains(':'))
        {
            if (!IPAddress.TryParse(raw, out _))
            {
                throw new ArgumentException(
                    $"{NutConfigKeys.Host} '{raw}' is not a valid IP address; a port belongs in {NutConfigKeys.Port}.");
            }

            WarnAboutEmbeddedPort(raw, port, logger);
            return raw;
        }

        if (IPAddress.TryParse(raw, out var v4))
        {
            var parts = raw.Split('.');
            if (Array.Exists(parts, IsOctalMisread))
            {
                throw new ArgumentException(
                    $"{NutConfigKeys.Host} '{raw}' is ambiguous: a part with a leading zero is read as octal, so it dials {v4}.");
            }

            if (parts.Length < 4)
            {
                logger?.LogWarning("{HostKey} '{Configured}' is a short-form IPv4 address; it dials {Address}.", NutConfigKeys.Host, raw, v4);
            }

            return raw;
        }

        if (IsHostName(raw))
        {
            return raw;
        }

        throw new ArgumentException(
            $"{NutConfigKeys.Host} '{raw}' is not a host name or an IP address (no port, scheme or path).");
    }

    private static void WarnAboutEmbeddedPort(string raw, int port, ILogger? logger)
    {
        var close = raw.IndexOf("]:", StringComparison.Ordinal);
        if (close < 0)
        {
            return;
        }

        var embedded = raw[(close + 2)..];
        if (embedded != port.ToString(CultureInfo.InvariantCulture))
        {
            logger?.LogWarning(
                "{HostKey} '{Configured}' carries port {Embedded}, which is ignored: the plugin connects to port {Port} from {PortKey}.",
                NutConfigKeys.Host, raw, embedded, port, NutConfigKeys.Port);
        }
    }

    private static bool IsOctalMisread(string part) =>
        part.Length > 1 && part[0] == '0' && part.All(char.IsAsciiDigit) && part.TrimStart('0').Length > 1;

    private static bool IsHostName(string value)
    {
        var name = value.EndsWith('.') ? value[..^1] : value;
        if (name.Length is 0 or > 253)
        {
            return false;
        }

        var labels = name.Split('.');
        return labels.All(l => l.Length is >= 1 and <= 63 && l[0] != '-' && l[^1] != '-'
                && l.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' || IsCombiningMark(c)))
            && !labels[^1].All(char.IsAsciiDigit);
    }

    private static bool IsCombiningMark(char c) =>
        CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;

    private static string ParseUpsName(string? raw)
    {
        if (raw is null)
        {
            throw new ArgumentException($"{NutConfigKeys.UpsName} is required — the UPS name as `LIST UPS` returns it.");
        }

        if (raw.Any(c => !char.IsAscii(c) || char.IsWhiteSpace(c) || char.IsControl(c) || c is '"' or '\\'))
        {
            throw new ArgumentException(
                $"{NutConfigKeys.UpsName} must be ASCII without whitespace, control characters, '\"' or '\\'.");
        }

        return raw;
    }

    private static int ParsePort(string? raw)
    {
        if (raw is null)
        {
            return DefaultPort;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        {
            throw new ArgumentException($"{NutConfigKeys.Port} '{raw}' is not a valid TCP port (expected 1-65535).");
        }

        return port;
    }

    private static TimeSpan ParsePollInterval(string? raw, ILogger? logger)
    {
        var seconds = DefaultPollSeconds;

        if (raw is not null)
        {
            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out seconds))
            {
                throw new ArgumentException($"{NutConfigKeys.PollIntervalSeconds} '{raw}' is not an integer.");
            }

            if (seconds < MinPollSeconds)
            {
                logger?.LogWarning(
                    "{Key}={Requested} is below the floor of {Floor}s and was raised to it.",
                    NutConfigKeys.PollIntervalSeconds, seconds, MinPollSeconds);
                seconds = MinPollSeconds;
            }
        }

        return TimeSpan.FromSeconds(seconds);
    }

    private static int? ParseNominalPower(string? raw)
    {
        if (raw is null)
        {
            return null;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var watts) || watts < 1)
        {
            throw new ArgumentException($"{NutConfigKeys.NominalPowerWatts} '{raw}' is not a positive integer.");
        }

        return watts;
    }
}
