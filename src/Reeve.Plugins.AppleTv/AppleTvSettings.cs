using System.Globalization;
using System.Net;
using AppleTvControlLibrary.Auth;

namespace Reeve.Plugins.AppleTv;

internal sealed record AppleTvSettings(
    string Host, int? CompanionPort, int AirPlayPort, string DeviceId, string Name,
    HapCredentials CompanionCredentials, HapCredentials? AirPlayCredentials)
{
    public const string HostKey = "host";
    public const string CompanionPortKey = "companionPort";
    public const string AirPlayPortKey = "airPlayPort";
    public const string NowPlayingKey = "nowPlaying";
    public const string DeviceIdKey = "deviceId";
    public const string NameKey = "name";
    public const string CompanionCredentialsKey = "companionCredentials";
    public const string AirPlayCredentialsKey = "airPlayCredentials";

    public const int DefaultAirPlayPort = 7000;
    public const string DefaultName = "Apple TV";

    private const string PairAgain = "Edit the instance and pair the Apple TV.";

    public static string? HostProblem(string? value)
    {
        const string wrong = "The address of the Apple TV is missing or is not a host name or IPv4 address.";
        const string ambiguous =
            "The address of the Apple TV is ambiguous. Write an IPv4 address as four plain decimal numbers, such as 192.0.2.20.";
        if (string.IsNullOrWhiteSpace(value)) return wrong;
        if (IPAddress.TryParse(value, out var address))
        {
            if (address.AddressFamily is not System.Net.Sockets.AddressFamily.InterNetwork) return wrong;
            return address.ToString() == value ? UnusableAddress(address) : ambiguous;
        }

        if (value.TrimEnd('.').Split('.').All(part => part.Length > 0 && char.IsAsciiDigit(part[0]))) return ambiguous;
        if (string.Equals(value.TrimEnd('.'), "localhost", StringComparison.OrdinalIgnoreCase)) return Unusable(value, "a loopback address");
        return Uri.CheckHostName(value) is UriHostNameType.Dns ? null : wrong;
    }

    private static string? UnusableAddress(IPAddress address)
    {
        var kind = address.GetAddressBytes()[0] switch
        {
            0 => "an unspecified address",
            127 => "a loopback address",
            >= 224 and < 240 => "a multicast address",
            >= 240 => "a broadcast or reserved address",
            _ => null,
        };
        return kind is null ? null : Unusable(address.ToString(), kind);
    }

    private static string Unusable(string address, string kind) =>
        $"The address {address} is {kind}, which no Apple TV has. Enter the address of the Apple TV itself.";

    public static bool TryParsePort(string? value, out int? port)
    {
        port = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed is < 1 or > 65535)
            return false;
        port = parsed;
        return true;
    }

    public static bool TryParse(IReadOnlyDictionary<string, string> config, out AppleTvSettings? settings, out string? error)
    {
        settings = null;
        var host = Text(config, HostKey);
        error = HostProblem(host);
        if (error is not null) return false;
        if (!TryParsePort(Text(config, CompanionPortKey), out var companionPort))
            error = "The Companion port has to be a number from 1 to 65535, or empty.";
        if (!TryParsePort(Text(config, AirPlayPortKey), out var airPlayPort))
            error = "The AirPlay port has to be a number from 1 to 65535, or empty.";
        if (Text(config, DeviceIdKey) is null)
            error = $"The identifier of the Apple TV is missing. {PairAgain}";
        if (ReadCredentials(Text(config, CompanionCredentialsKey)) is null)
            error = $"The Companion pairing is missing or damaged. {PairAgain}";
        var airPlayText = Text(config, AirPlayCredentialsKey);
        var airPlay = ReadCredentials(airPlayText);
        if (airPlayText is not null && airPlay is null)
            error = $"The AirPlay pairing is damaged. {PairAgain}";
        if (error is not null) return false;

        settings = new AppleTvSettings(
            host!, companionPort, airPlayPort ?? DefaultAirPlayPort, Text(config, DeviceIdKey)!, Text(config, NameKey) ?? DefaultName,
            ReadCredentials(Text(config, CompanionCredentialsKey))!, airPlay);
        return true;
    }

    private static HapCredentials? ReadCredentials(string? value)
    {
        if (value is null) return null;
        try
        {
            var credentials = HapCredentials.Parse(value);
            return credentials.Type is AuthenticationType.Hap ? credentials : null;
        }
        catch (InvalidCredentialsException)
        {
            return null;
        }
    }

    private static string? Text(IReadOnlyDictionary<string, string> config, string key) =>
        config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
}
