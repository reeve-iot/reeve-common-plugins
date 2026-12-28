using System.Globalization;

namespace Reeve.Plugins.HomeConnect;

internal sealed record HomeConnectRegion(string Id, string Label, Uri Api, bool NeedsClientSecret)
{
    public static HomeConnectRegion World { get; } =
        new("world", "Everywhere except China", new Uri("https://api.home-connect.com"), true);

    public static HomeConnectRegion China { get; } =
        new("china", "China", new Uri("https://api.home-connect.cn"), true);

    public static HomeConnectRegion Simulator { get; } =
        new("simulator", "Simulated appliances of the developer portal", new Uri("https://simulator.home-connect.com"), false);

    public static IReadOnlyList<HomeConnectRegion> All { get; } = [World, China, Simulator];

    public static HomeConnectRegion? Find(string? id)
        => All.FirstOrDefault(region => string.Equals(region.Id, id, StringComparison.Ordinal));
}

internal sealed record HomeConnectSettings(HomeConnectRegion Region, string ClientId, string ClientSecret, HomeConnectSignIn SignIn)
{
    public const string RegionKey = "Region";
    public const string ClientIdKey = "ClientId";
    public const string ClientSecretKey = "ClientSecret";
    public const string RefreshTokenKey = "RefreshToken";
    public const string AccessTokenKey = "AccessToken";
    public const string AccessTokenExpiresKey = "AccessTokenExpires";

    public static readonly string[] SecretKeys = [ClientSecretKey, RefreshTokenKey, AccessTokenKey];

    public static bool TryRead(
        IReadOnlyDictionary<string, string> config, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out HomeConnectSettings? settings,
        out string? problem)
    {
        settings = null;
        var clientId = Text(config, ClientIdKey);
        var secret = Text(config, ClientSecretKey);
        if (HomeConnectRegion.Find(Text(config, RegionKey)) is not { } region)
        {
            problem = "The region is not one the plugin knows. Edit the instance and choose it again.";
            return false;
        }

        problem = ApplicationProblem(region, clientId, secret)
            ?? (Text(config, RefreshTokenKey).Length == 0
                ? "Nobody has signed in to Home Connect yet. Edit the instance to sign in."
                : null);
        if (problem is not null)
        {
            return false;
        }

        settings = new HomeConnectSettings(region, clientId, secret, HomeConnectSignIn.Read(config));
        return true;
    }

    public static string? ApplicationProblem(HomeConnectRegion region, string clientId, string clientSecret)
    {
        if (clientId.Length == 0)
        {
            return "Enter the client ID of your application from developer.home-connect.com.";
        }

        return region.NeedsClientSecret && clientSecret.Length == 0
            ? "Enter the client secret of your application. Home Connect asks for it every time it renews the sign-in."
            : null;
    }

    public static string Text(IReadOnlyDictionary<string, string> config, string key)
        => config.TryGetValue(key, out var value) ? value?.Trim() ?? "" : "";
}

internal sealed record HomeConnectSignIn(string RefreshToken, string AccessToken, DateTimeOffset Expires)
{
    public static HomeConnectSignIn Read(IReadOnlyDictionary<string, string> config)
        => new(
            HomeConnectSettings.Text(config, HomeConnectSettings.RefreshTokenKey),
            HomeConnectSettings.Text(config, HomeConnectSettings.AccessTokenKey),
            DateTimeOffset.TryParse(
                HomeConnectSettings.Text(config, HomeConnectSettings.AccessTokenExpiresKey),
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires)
                ? expires
                : DateTimeOffset.MinValue);

    public string ExpiresText => Expires.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public override string ToString() => $"sign-in until {ExpiresText}";
}
