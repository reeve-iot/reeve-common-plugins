namespace Reeve.Plugins.LgThinQ.Api;

internal enum ThinQErrorKind
{
    Other,
    AccountRefused,
    CallLimit,
    DeviceOffline,
    CommandRefused,
    Unconfirmed,
}

internal sealed class ThinQApiException(string code, string message, ThinQErrorKind kind) : Exception(message)
{
    public string Code { get; } = code;

    public ThinQErrorKind Kind { get; } = kind;

    public bool ConcernsWholeAccount => Kind is ThinQErrorKind.AccountRefused or ThinQErrorKind.CallLimit;
}

internal static class ThinQErrors
{
    public const string WithoutCode = "http";
    public const string AlreadySubscribed = "1207";
    public const string NotConnected = "1222";
    public const string NotInThisState = "2302";
    public const string AlreadyOff = "2304";

    private const string RenewToken =
        "LG refuses the access token. Create a new one at https://connect-pat.lgthinq.com and set it in AccessToken.";

    private const string CheckApiKey =
        "LG refuses the API key. Copy it again from LG's ThinQ Connect API documentation and set it in ApiKey.";

    private static readonly Dictionary<string, (ThinQErrorKind Kind, string Message)> Known = new(StringComparer.Ordinal)
    {
        ["1103"] = (ThinQErrorKind.AccountRefused, RenewToken),
        ["1218"] = (ThinQErrorKind.AccountRefused, RenewToken),
        ["1301"] = (ThinQErrorKind.AccountRefused, CheckApiKey),
        ["1302"] = (ThinQErrorKind.AccountRefused, RenewToken),
        ["1303"] = (ThinQErrorKind.AccountRefused, "LG does not know the user of the access token in this country. Check Country and AccessToken."),
        ["1304"] = (ThinQErrorKind.AccountRefused, "LG asks for its terms to be accepted. Open the LG ThinQ app with this account and accept them."),
        ["1307"] = (ThinQErrorKind.AccountRefused, "LG does not serve this country. Check Country."),
        ["1310"] = (ThinQErrorKind.AccountRefused, "LG serves this account from another region. Check Country."),
        ["1305"] = (ThinQErrorKind.CallLimit, "LG does not allow this API call at the moment, which it also answers when an account made too many calls."),
        ["1309"] = (ThinQErrorKind.CallLimit, "LG does not allow this API call at the moment, which it also answers when an account made too many calls."),
        ["1306"] = (ThinQErrorKind.CallLimit, "The account has used up the number of API calls LG allows."),
        [NotConnected] = (ThinQErrorKind.DeviceOffline, "The appliance is not connected to the LG cloud."),
        ["1220"] = (ThinQErrorKind.CommandRefused, "LG does not support this function on the appliance."),
        ["1308"] = (ThinQErrorKind.CommandRefused, "The access token does not include control of appliances. Create one with every feature selected."),
        ["2000"] = (ThinQErrorKind.Unconfirmed, "LG's server failed."),
        ["2207"] = (ThinQErrorKind.CommandRefused, "The appliance does not know this command."),
        ["2208"] = (ThinQErrorKind.CommandRefused, "The appliance did not carry out the command."),
        ["2209"] = (ThinQErrorKind.Unconfirmed, "The appliance did not answer LG in time."),
        ["2301"] = (ThinQErrorKind.CommandRefused, "Remote control is switched off at the appliance. Switch on remote start there first."),
        [NotInThisState] = (ThinQErrorKind.CommandRefused, "The appliance does not take this command in its present state."),
        ["2303"] = (ThinQErrorKind.CommandRefused, "The appliance reports an error and takes no command."),
        [AlreadyOff] = (ThinQErrorKind.CommandRefused, "The appliance is switched off. Switch it on first."),
        ["2305"] = (ThinQErrorKind.CommandRefused, "The appliance does not take this command in its present mode."),
    };

    public static ThinQApiException From(string? code, int status)
    {
        if (code is not null && Known.TryGetValue(code, out var known))
        {
            return new ThinQApiException(code, $"{known.Message} (LG error {code})", known.Kind);
        }

        return (code, status) switch
        {
            (null, 403) => new ThinQApiException(WithoutCode,
                "LG refuses the request without a reason of its own, which points to the API key. Check ApiKey first, then AccessToken. (HTTP 403)",
                ThinQErrorKind.AccountRefused),
            (null, 401) => new ThinQApiException(WithoutCode, $"{RenewToken} (HTTP {status})", ThinQErrorKind.AccountRefused),
            (null, 429) => new ThinQApiException(WithoutCode, $"{Known["1306"].Message} (HTTP 429)", ThinQErrorKind.CallLimit),
            (null, >= 500) => new ThinQApiException(WithoutCode, $"LG's server failed with HTTP status {status}.", ThinQErrorKind.Unconfirmed),
            (null, _) => new ThinQApiException(WithoutCode, $"LG answered with HTTP status {status}.", ThinQErrorKind.Other),
            _ => new ThinQApiException(code, $"LG answered with error {code}.", ThinQErrorKind.Other),
        };
    }
}
