using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace Reeve.Plugins.LgThinQ.Api;

internal static partial class ThinQRegions
{
    public const string AsiaPacificHost = "api-kic.lgthinq.com";
    public const string AmericasHost = "api-aic.lgthinq.com";
    public const string EuropeMiddleEastAfricaHost = "api-eic.lgthinq.com";

    public static readonly IReadOnlyList<string> Hosts = [AsiaPacificHost, AmericasHost, EuropeMiddleEastAfricaHost];

    private static readonly FrozenDictionary<string, string> HostByCountry = Build(
        (AsiaPacificHost, AsiaPacificCountries),
        (AmericasHost, AmericasCountries),
        (EuropeMiddleEastAfricaHost, EuropeMiddleEastAfricaCountries));

    private const string AsiaPacificCountries =
        "AU BD CN HK ID IN JP KH KR LA LK MM MY NP NZ PH SG TH TW VN";

    private const string AmericasCountries =
        "AG AR AW BB BO BR BS BZ CA CL CO CR CU DM DO EC GD GT GY HN HT JM KN LC MX NI PA PE PR PY SR SV TT " +
        "US UY VC VE";

    private const string EuropeMiddleEastAfricaCountries =
        "AE AF AL AM AO AT AZ BA BE BF BG BH BJ BY CD CF CG CH CI CM CV CY CZ DE DJ DK DZ EE EG ES ET FI FR " +
        "GA GB GE GH GM GN GQ GR HR HU IE IL IQ IR IS IT JO KE KG KW KZ LB LR LT LU LV LY MA MD ME MK ML MR " +
        "MT MU MW NE NG NL NO OM PK PL PS PT QA RO RS RU RW SA SD SE SI SK SL SN SO ST SY TD TG TN TR TZ UA " +
        "UG UZ XK YE ZA ZM";

    public static string? HostFor(string country) => HostByCountry.GetValueOrDefault(country);

    public static bool IsPushServer(Uri server) => PushServer().IsMatch(server.Host);

    [GeneratedRegex(@"^([a-z0-9-]+(\.ats)?\.iot\.[a-z0-9-]+\.amazonaws\.com(\.cn)?|([a-z0-9-]+\.)+lgthinq\.com)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PushServer();

    private static FrozenDictionary<string, string> Build(params (string Host, string Countries)[] regions) =>
        regions
            .SelectMany(region => region.Countries.Split(' ').Select(country => (country, region.Host)))
            .ToFrozenDictionary(entry => entry.country, entry => entry.Host, StringComparer.Ordinal);
}
