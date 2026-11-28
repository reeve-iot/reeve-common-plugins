using Reeve.PluginAbstractions;
using Reeve.Plugins.MideaAc.Cloud;

namespace Reeve.Plugins.MideaAc;

public sealed class MideaAcPluginFactory : IPluginFactory
{
    public string PluginTypeId => "midea-ac";
    public string DisplayName => "Midea Air Conditioner";

    public string Description =>
        "Controls a Midea-protocol air conditioner over the local network (TCP 6444). " +
        "Works with rebrands whose vendor app is NetHome Plus. Once paired, no cloud connection is used.";

    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyList<string> RequestedPermissions =>
        new[] { PluginPermissions.Storage, PluginPermissions.HttpOutbound };

    public IReadOnlyList<string> RequestedHosts { get; } = [MideaNetHomePlusCloud.Host];

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField("DeviceIp", "Air conditioner IP address", PluginConfigFieldType.Text,
            Required: true, Sensitive: false, DefaultValue: null,
            Description: "e.g. 192.0.2.33. Must be reachable from the backend — broadcast discovery does not cross a VLAN boundary."),

        new PluginConfigField("PollIntervalSeconds", "Poll interval (s)", PluginConfigFieldType.Integer,
            Required: false, Sensitive: false, DefaultValue: "60",
            Description: "Minimum 30 s. Polling faster drops the air conditioner's WiFi module off the network until it is power-cycled; a lower value is raised to 30 s."),

        new PluginConfigField("MideaAccount", "NetHome Plus account", PluginConfigFieldType.Text,
            Required: false, Sensitive: false, DefaultValue: null,
            Description: "Optional. Empty = the built-in service account. Supply your own if the built-in one stops working."),

        new PluginConfigField("MideaPassword", "NetHome Plus password", PluginConfigFieldType.Password,
            Required: false, Sensitive: true, DefaultValue: null,
            Description: "Password for the account above."),

        new PluginConfigField("MideaRegion", "Region", PluginConfigFieldType.Text,
            Required: false, Sensitive: false, DefaultValue: MideaAcConfig.DefaultRegion,
            Description: "DE, KR or US. Use DE for Europe."),

        new PluginConfigField("DeviceId", "Device id", PluginConfigFieldType.Text,
            Required: false, Sensitive: false, DefaultValue: null,
            Description: "Advanced. A text field because real device ids exceed a 32-bit integer."),

        new PluginConfigField("Token", "Token", PluginConfigFieldType.Password,
            Required: false, Sensitive: true, DefaultValue: null,
            Description: "Advanced. 128 hex characters. Filling this and Key skips the cloud entirely."),

        new PluginConfigField("Key", "Key", PluginConfigFieldType.Password,
            Required: false, Sensitive: true, DefaultValue: null,
            Description: "Advanced. 64 hex characters. Supplied together with Token."),

        new PluginConfigField("Port", "Port", PluginConfigFieldType.Integer,
            Required: false, Sensitive: false, DefaultValue: "6444",
            Description: "Advanced. Change only behind NAT."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new MideaAcPlugin(instanceId, config, host);
}
