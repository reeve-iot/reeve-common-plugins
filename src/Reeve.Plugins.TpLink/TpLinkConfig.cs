using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Reeve.Plugins.TpLink.Protocol;

namespace Reeve.Plugins.TpLink;

internal sealed record TpLinkConfig(
    TpLinkAccount? Account, bool Searches, IReadOnlyList<string> Addresses, TimeSpan ScanInterval, TimeSpan PollInterval, bool AllowsOldTapoLogin)
{
    public const string EmailKey = "Email";
    public const string PasswordKey = "Password";
    public const string DiscoveryModeKey = "DiscoveryMode";
    public const string DiscoveryModeSearch = "Search";
    public const string DiscoveryModeListed = "Listed";
    public const string AddressesKey = "Addresses";
    public const string ScanIntervalKey = "ScanIntervalMinutes";
    public const string PollIntervalKey = "PollIntervalSeconds";
    public const string OldTapoLoginKey = "AllowOldTapoLogin";

    public const int MaxAddresses = 64;

    public static TpLinkConfig Parse(IReadOnlyDictionary<string, string> config, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(config);

        var email = Read(config, EmailKey);
        var password = config.GetValueOrDefault(PasswordKey);
        if (email is null != string.IsNullOrEmpty(password))
        {
            throw new ArgumentException("Enter both the account e-mail and the account password, or neither when every device speaks the old Kasa protocol.");
        }

        var mode = Read(config, DiscoveryModeKey) ?? DiscoveryModeSearch;
        if (mode is not (DiscoveryModeSearch or DiscoveryModeListed))
        {
            throw new ArgumentException($"Discovery mode is not one of {DiscoveryModeSearch}, {DiscoveryModeListed}.");
        }

        var addresses = (Read(config, AddressesKey) ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        ValidateAddresses(addresses);
        if (mode == DiscoveryModeListed && addresses.Count == 0)
        {
            throw new ArgumentException("List at least one device address, or let the plugin search the network.");
        }

        return new TpLinkConfig(
            email is null ? null : new TpLinkAccount(email, password!),
            mode == DiscoveryModeSearch,
            addresses,
            TimeSpan.FromMinutes(ParseInterval(config, ScanIntervalKey, 5, 1, 1440, logger)),
            TimeSpan.FromSeconds(ParseInterval(config, PollIntervalKey, 10, 5, 3600, logger)),
            ParseFlag(config, OldTapoLoginKey));
    }

    private static string? Read(IReadOnlyDictionary<string, string> config, string key) =>
        config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static void ValidateAddresses(List<string> addresses)
    {
        if (addresses.Count > MaxAddresses)
        {
            throw new ArgumentException($"At most {MaxAddresses} device addresses can be listed.");
        }

        for (var i = 0; i < addresses.Count; i++)
        {
            if (ProblemOf(addresses[i]) is { } problem)
            {
                throw new ArgumentException($"The device address at position {i + 1} is {problem}. Write each as 192.0.2.30 or as a host name.");
            }
        }
    }

    private static string? ProblemOf(string entry)
    {
        const string notPlain = "not a plain IPv4 address or host name";
        if (IPAddress.TryParse(entry, out var address))
        {
            return address.AddressFamily != AddressFamily.InterNetwork || address.ToString() != entry
                ? notPlain
                : address.GetAddressBytes()[0] is 0 or >= 224 ? "not the address of one device" : null;
        }

        return Uri.CheckHostName(entry) != UriHostNameType.Dns || entry.TrimEnd('.').Split('.')[^1].All(char.IsAsciiDigit)
            ? notPlain
            : null;
    }

    private static int ParseInterval(IReadOnlyDictionary<string, string> config, string key, int fallback, int min, int max, ILogger logger)
    {
        if (Read(config, key) is not { } text)
        {
            return fallback;
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value is 0 || value > max)
        {
            throw new ArgumentException($"{key} must be a whole number from {min} to {max}.");
        }

        if (value < min)
        {
            logger.LogWarning("{Key} {Requested} is below the minimum; using {Minimum}.", key, value, min);
            return min;
        }

        return value;
    }

    private static bool ParseFlag(IReadOnlyDictionary<string, string> config, string key) => Read(config, key) switch
    {
        null => false,
        { } text when bool.TryParse(text, out var flag) => flag,
        _ => throw new ArgumentException($"{key} must be true or false."),
    };
}
