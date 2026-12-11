using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.MideaAc;

public sealed class MideaAcConfig
{
    private const string TokenKey = "Token";

    public const int MinPollSeconds = 30;

    public const int DefaultPollSeconds = 60;
    public const int DefaultPort = 6444;
    public const int TokenHexLength = 128;
    public const int KeyHexLength = 64;
    public const string DefaultRegion = "DE";
    public const string DefaultFriendlyName = "AC";

    public static string DefaultFriendlyNameFor(Guid instanceId) =>
        $"{DefaultFriendlyName} - {instanceId.ToString("N", CultureInfo.InvariantCulture)[..8]}";

    public required IPAddress DeviceIp { get; init; }
    public required int Port { get; init; }
    public required string FriendlyName { get; init; }
    public required TimeSpan PollInterval { get; init; }

    public ulong? DeviceId { get; init; }
    public string? Token { get; init; }
    public string? Key { get; init; }

    public string? MideaAccount { get; init; }
    public string? MideaPassword { get; init; }
    public required string MideaRegion { get; init; }

    public bool HasManualCredentials => Token is not null && Key is not null;

    public bool NeedsCloudCredentials => !HasManualCredentials;

    public static MideaAcConfig Parse(
        IReadOnlyDictionary<string, string> config,
        ILogger? logger = null,
        Guid instanceId = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        var deviceIp = ParseIp(Get(config, "DeviceIp"));
        var port = ParsePort(Get(config, "Port"));
        var poll = ParsePollInterval(Get(config, "PollIntervalSeconds"), logger);

        var deviceId = ParseDeviceId(Get(config, "DeviceId"));
        var token = ParseHexSecret(Get(config, TokenKey), TokenKey, TokenHexLength);
        var key = ParseHexSecret(Get(config, "Key"), "Key", KeyHexLength);

        ValidateCredentialCompleteness(deviceId, token, key);

        return new MideaAcConfig
        {
            DeviceIp = deviceIp,
            Port = port,
            FriendlyName = DefaultFriendlyNameFor(instanceId),
            PollInterval = poll,
            DeviceId = deviceId,
            Token = token,
            Key = key,
            MideaAccount = Get(config, "MideaAccount"),
            MideaPassword = Get(config, "MideaPassword"),
            MideaRegion = Get(config, "MideaRegion") is { Length: > 0 } r ? r.ToUpperInvariant() : DefaultRegion,
        };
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

    private static IPAddress ParseIp(string? raw)
    {
        if (raw is null)
        {
            throw new ArgumentException("DeviceIp is required — the air conditioner cannot be discovered by broadcast across an L3 boundary, so its address must be configured explicitly.");
        }

        if (raw.Contains(':', StringComparison.Ordinal))
        {
            return ParseIpv6(raw);
        }

        var parts = raw.Split('.');
        if (parts.Length != 4)
        {
            throw new ArgumentException(
                $"DeviceIp '{raw}' is not a valid IP address — expected four dot-separated octets, got {parts.Length}.");
        }

        var octets = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            octets[i] = ParseOctet(raw, parts[i], i + 1);
        }

        return new IPAddress(octets);
    }

    private static IPAddress ParseIpv6(string raw)
    {
        if (IPAddress.TryParse(raw, out var v6) && v6.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return v6;
        }

        throw new ArgumentException($"DeviceIp '{raw}' is not a valid IPv6 address.");
    }

    private static byte ParseOctet(string raw, string part, int position)
    {
        if (part.Length is 0 or > 3)
        {
            throw new ArgumentException($"DeviceIp '{raw}' is not a valid IP address — octet {position} is malformed.");
        }

        if (part.Length > 1 && part[0] == '0')
        {
            throw new ArgumentException(
                $"DeviceIp '{raw}' is not a valid IP address — octet {position} has a leading zero, " +
                "which some parsers read as octal. Write it without padding (e.g. 192.0.2.33).");
        }

        foreach (var c in part)
        {
            if (c is < '0' or > '9')
            {
                throw new ArgumentException($"DeviceIp '{raw}' is not a valid IP address — octet {position} is not numeric.");
            }
        }

        var value = int.Parse(part, CultureInfo.InvariantCulture);
        if (value > 255)
        {
            throw new ArgumentException($"DeviceIp '{raw}' is not a valid IP address — octet {position} is out of range (0-255).");
        }

        return (byte)value;
    }

    private static int ParsePort(string? raw)
    {
        if (raw is null)
        {
            return DefaultPort;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        {
            throw new ArgumentException($"Port '{raw}' is not a valid TCP port (expected 1-65535).");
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
                throw new ArgumentException($"PollIntervalSeconds '{raw}' is not an integer.");
            }

            if (seconds < MinPollSeconds)
            {
                logger?.LogWarning(
                    "PollIntervalSeconds={Requested} is below the device floor of {Floor}s and was raised to {RaisedTo}s. " +
                    "Polling a Midea WiFi module faster than that drops it off the network until it is power-cycled.",
                    seconds, MinPollSeconds, MinPollSeconds);
                seconds = MinPollSeconds;
            }
        }

        return TimeSpan.FromSeconds(seconds);
    }

    private static ulong? ParseDeviceId(string? raw)
    {
        if (raw is null)
        {
            return null;
        }

        if (!ulong.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            throw new ArgumentException($"DeviceId '{raw}' is not a positive integer.");
        }

        if (id == 0)
        {
            throw new ArgumentException("DeviceId must not be zero.");
        }

        return id;
    }

    private static string? ParseHexSecret(string? raw, string fieldName, int expectedHexLength)
    {
        if (raw is null)
        {
            return null;
        }

        if (raw.Length != expectedHexLength)
        {
            throw new ArgumentException(
                $"{fieldName} must be exactly {expectedHexLength} hex characters, got {raw.Length}.");
        }

        foreach (var c in raw)
        {
            var isHex = c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
            if (!isHex)
            {
                throw new ArgumentException(
                    $"{fieldName} must be hexadecimal; it contains at least one non-hex character.");
            }
        }

        return raw.ToLowerInvariant();
    }

    private static void ValidateCredentialCompleteness(ulong? deviceId, string? token, string? key)
    {
        _ = deviceId;

        if (token is null && key is null)
        {
            return;
        }

        if (token is null || key is null)
        {
            var supplied = token is not null ? TokenKey : "Key";
            var missing = token is null ? TokenKey : "Key";

            throw new ArgumentException(
                $"Token and Key must be supplied together or not at all. Supplied: {supplied}. Missing: {missing}. " +
                "Leave both empty to have the plugin fetch them from the Midea cloud.");
        }
    }

    public override string ToString() =>
        $"MideaAcConfig {{ DeviceIp = {DeviceIp}, Port = {Port}, FriendlyName = {FriendlyName}, " +
        $"PollInterval = {PollInterval.TotalSeconds}s, DeviceId = {DeviceId?.ToString(CultureInfo.InvariantCulture) ?? "(none)"}, " +
        $"Token = {Redacted(Token)}, Key = {Redacted(Key)}, MideaAccount = {Masked(MideaAccount)}, " +
        $"MideaPassword = {Redacted(MideaPassword)}, MideaRegion = {MideaRegion} }}";

    private static string Redacted(string? value) => value is null ? "(none)" : "(set, redacted)";

    // The account is the operator's email address, and this string is logged at Information on every start: keep
    // enough to tell accounts apart (first character and domain), not the address itself.
    internal static string Masked(string? account)
    {
        if (account is null)
            return "(none)";
        var at = account.LastIndexOf('@');
        return at > 0 ? $"{account[0]}***{account[at..]}" : "(set, redacted)";
    }
}
