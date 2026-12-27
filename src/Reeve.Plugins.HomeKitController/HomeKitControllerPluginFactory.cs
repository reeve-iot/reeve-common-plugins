using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HomeKitController;

public sealed class HomeKitControllerPluginFactory : IPluginFactory
{
    public string PluginTypeId => "homekit-controller";

    public string DisplayName => "HomeKit Device";

    public string Description =>
        "Pairs with a HomeKit accessory or bridge over the local network and controls it directly, without an Apple home hub.";

    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyList<string> RequestedPermissions => new[] { PluginPermissions.Storage };

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(HomeKitConfig.HostField, "Accessory address", PluginConfigFieldType.Text,
            Required: true, Sensitive: false, DefaultValue: null,
            Description: "The IP address or host name of the accessory or bridge, e.g. 192.0.2.40."),

        new PluginConfigField(HomeKitConfig.PortField, "Port", PluginConfigFieldType.Integer,
            Required: false, Sensitive: false, DefaultValue: null,
            Description: "Leave empty to look the port up over mDNS on every connection. Set it when multicast does not reach the backend; many accessories change their port when they restart."),

        new PluginConfigField(HomeKitConfig.PollIntervalField, "Poll interval (s)", PluginConfigFieldType.Integer,
            Required: false, Sensitive: false, DefaultValue: "60",
            Description: "How often every value is read again, besides the changes the accessory pushes. 10 to 3600 s; a lower value is raised to 10 s."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new HomeKitControllerPlugin(instanceId, config, host);
}
