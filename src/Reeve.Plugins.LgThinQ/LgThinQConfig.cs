using System.Globalization;
using Microsoft.Extensions.Logging;
using Reeve.Plugins.LgThinQ.Api;

namespace Reeve.Plugins.LgThinQ;

internal sealed record LgThinQConfig(string AccessToken, string ApiKey, string Country, string ApiHost, TimeSpan RefreshInterval)
{
    public const string AccessTokenKey = "AccessToken";
    public const string ApiKeyKey = "ApiKey";
    public const string CountryKey = "Country";
    public const string RefreshIntervalKey = "RefreshIntervalMinutes";

    public const int DefaultRefreshMinutes = 60;
    public const int MinRefreshMinutes = 15;
    public const int MaxRefreshMinutes = 1440;

    public static LgThinQConfig Parse(IReadOnlyDictionary<string, string> config, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(config);

        var token = Read(config, AccessTokenKey)
            ?? throw new ArgumentException("Set AccessToken to a personal access token from https://connect-pat.lgthinq.com.");
        if (!IsHeaderSafe(token))
        {
            throw new ArgumentException("AccessToken holds a character that no access token has. Copy the token again, without spaces or quotes.");
        }

        var apiKey = Read(config, ApiKeyKey)
            ?? throw new ArgumentException("Set ApiKey to the API key of LG's ThinQ Connect API. The plugin has none of its own; its README says where LG gives it.");
        if (!IsHeaderSafe(apiKey))
        {
            throw new ArgumentException("ApiKey holds a character that no API key has. Copy the key again, without spaces or quotes.");
        }

        var country = Read(config, CountryKey)?.ToUpperInvariant()
            ?? throw new ArgumentException("Set Country to the two-letter code of the country the LG account is registered in.");
        var host = ThinQRegions.HostFor(country)
            ?? throw new ArgumentException("Country is not a two-letter country code that LG ThinQ Connect serves.");

        return new LgThinQConfig(token, apiKey, country, host, ParseInterval(Read(config, RefreshIntervalKey), logger));
    }

    public override string ToString() => $"{Country} on {ApiHost}, refreshed every {RefreshInterval.TotalMinutes:0} min";

    private static bool IsHeaderSafe(string value) =>
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '~' or '+' or '/' or '=');

    private static string? Read(IReadOnlyDictionary<string, string> config, string key) =>
        config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static TimeSpan ParseInterval(string? text, ILogger logger)
    {
        if (text is null)
        {
            return TimeSpan.FromMinutes(DefaultRefreshMinutes);
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            || minutes is <= 0 or > MaxRefreshMinutes)
        {
            throw new ArgumentException(
                $"RefreshIntervalMinutes must be a whole number of minutes from {MinRefreshMinutes} to {MaxRefreshMinutes}.");
        }

        if (minutes < MinRefreshMinutes)
        {
            logger.LogWarning(
                "RefreshIntervalMinutes {Requested} is below the minimum; using {Minimum} min.", minutes, MinRefreshMinutes);
            minutes = MinRefreshMinutes;
        }

        return TimeSpan.FromMinutes(minutes);
    }
}
