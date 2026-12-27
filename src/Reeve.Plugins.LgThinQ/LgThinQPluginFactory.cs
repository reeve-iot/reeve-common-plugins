using Reeve.PluginAbstractions;
using Reeve.Plugins.LgThinQ.Api;

namespace Reeve.Plugins.LgThinQ;

public sealed class LgThinQPluginFactory : IPluginFactory
{
    public string PluginTypeId => "lg-thinq";

    public string DisplayName => "LG ThinQ";

    public string Description =>
        "Watches and controls the LG appliances of one ThinQ account through LG's official ThinQ Connect cloud API: " +
        "air conditioners, air purifiers, dehumidifiers, hoods, refrigerators, kimchi refrigerators, washers and dryers. " +
        "LG issues the access token for personal, non-commercial use.";

    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyList<string> RequestedPermissions => [PluginPermissions.HttpOutbound, PluginPermissions.Settings];

    public IReadOnlyList<string> RequestedHosts => ThinQRegions.Hosts;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(LgThinQConfig.AccessTokenKey, "Personal access token", PluginConfigFieldType.Password,
            Required: true, Sensitive: true, DefaultValue: null,
            Description: "Create it at https://connect-pat.lgthinq.com with the LG account the appliances are registered to, with every feature selected."),

        new PluginConfigField(LgThinQConfig.ApiKeyKey, "API key", PluginConfigFieldType.Password,
            Required: true, Sensitive: true, DefaultValue: null,
            Description: "The x-api-key that LG's ThinQ Connect API expects beside the token. It is not personal: LG gives one fixed value in its API documentation at https://smartsolution.developer.lge.com/en/apiManage/thinq_connect, and LG's official Python SDK (thinqconnect) carries one. The plugin has none built in."),

        new PluginConfigField(LgThinQConfig.CountryKey, "Country", PluginConfigFieldType.Text,
            Required: true, Sensitive: false, DefaultValue: null,
            Description: "Two-letter ISO code of the country the LG account is registered in, e.g. PL, DE, US or KR. It selects LG's regional server."),

        new PluginConfigField(LgThinQConfig.RefreshIntervalKey, "Refresh interval (min)", PluginConfigFieldType.Integer,
            Required: false, Sensitive: false, DefaultValue: "60",
            Description: "LG pushes changes as they happen; this is how often everything is read again to catch what was missed. LG limits the number of calls. Minimum 15 min; a lower value is raised to 15 min."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new LgThinQPlugin(instanceId, config, host);
}
