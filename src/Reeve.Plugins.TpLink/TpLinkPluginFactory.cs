using Reeve.PluginAbstractions;

namespace Reeve.Plugins.TpLink;

public sealed class TpLinkPluginFactory : IPluginFactory
{
    public string PluginTypeId => "tplink";

    public string DisplayName => "TP-Link Kasa and Tapo";

    public string Description =>
        "Controls TP-Link Kasa and Tapo plugs, power strips, switches, dimmers, bulbs and light strips over the local network, " +
        "with energy metering. The TP-Link cloud is never contacted.";

    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyList<string> RequestedPermissions => [PluginPermissions.HttpOutbound, PluginPermissions.Storage];

    public IReadOnlyList<string> RequestedHosts => ["*"];

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(TpLinkConfig.EmailKey, "Account e-mail", PluginConfigFieldType.Text,
            Required: false, Sensitive: true, DefaultValue: null,
            Description: "E-mail address of the TP-Link account the devices were set up with. Tapo and newer Kasa devices ask for it on the local network; it is never sent to TP-Link."),
        new PluginConfigField(TpLinkConfig.PasswordKey, "Account password", PluginConfigFieldType.Password,
            Required: false, Sensitive: true, DefaultValue: null,
            Description: "Password of that account. Leave both empty when all your devices are older Kasa models."),
        new PluginConfigField(TpLinkConfig.DiscoveryModeKey, "Discovery", PluginConfigFieldType.Select,
            Required: true, Sensitive: false, DefaultValue: TpLinkConfig.DiscoveryModeSearch,
            Description: "Whether the plugin searches the local network by broadcast in addition to the listed addresses.")
        {
            Options =
            [
                new PluginConfigFieldOption(TpLinkConfig.DiscoveryModeSearch, "Search the network and use the listed addresses"),
                new PluginConfigFieldOption(TpLinkConfig.DiscoveryModeListed, "Listed addresses only"),
            ],
        },
        new PluginConfigField(TpLinkConfig.AddressesKey, "Device addresses", PluginConfigFieldType.Text,
            Required: false, Sensitive: false, DefaultValue: "",
            Description: "Comma-separated IPv4 addresses or host names of devices that a broadcast does not reach, e.g. 192.0.2.30, 192.0.2.31."),
        new PluginConfigField(TpLinkConfig.ScanIntervalKey, "Search interval (min)", PluginConfigFieldType.Integer,
            Required: false, Sensitive: false, DefaultValue: "5",
            Description: "How often the plugin looks for new and moved devices."),
        new PluginConfigField(TpLinkConfig.PollIntervalKey, "Poll interval (s)", PluginConfigFieldType.Integer,
            Required: false, Sensitive: false, DefaultValue: "10",
            Description: "How often each device is asked for its state. Minimum 5 s; a lower value is raised to 5 s."),
        new PluginConfigField(TpLinkConfig.OldTapoLoginKey, "Allow the old Tapo login", PluginConfigFieldType.Boolean,
            Required: false, Sensitive: false, DefaultValue: "false",
            Description: "For Tapo devices with firmware from before 2023. This login hands the account password to whatever answers at the device's address, so leave it off unless you need it."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new TpLinkPlugin(instanceId, config, host);
}
