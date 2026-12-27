using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Broadlink;

public sealed class BroadlinkPluginFactory : IPluginFactory
{
    public string PluginTypeId => "broadlink";

    public string DisplayName => "Broadlink";

    public string Description =>
        "Controls a Broadlink device over the local network: universal IR/RF remotes of the RM family, " +
        "smart plugs and power strips of the SP, MP and BG families, and the A1 and A2 sensors.";

    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyList<string> RequestedPermissions => [PluginPermissions.Storage];

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(BroadlinkConfig.HostKey, "Device IP address", PluginConfigFieldType.Text,
            Required: true, Sensitive: false, DefaultValue: null,
            Description: "The IPv4 address of the device, such as 192.0.2.33. Give the device a fixed address on your router."),

        new PluginConfigField(BroadlinkConfig.PollIntervalKey, "Poll interval (s)", PluginConfigFieldType.Integer,
            Required: false, Sensitive: false, DefaultValue: null,
            Description: "Empty = 10 s for the A1 and A2 sensors and 60 s for every other device. Minimum 5 s; a lower value is raised to 5 s. Maximum 120 s."),

        new PluginConfigField(BroadlinkConfig.PortKey, "Port", PluginConfigFieldType.Integer,
            Required: false, Sensitive: false, DefaultValue: "80",
            Description: "Advanced. The UDP port of the device. Change it only behind NAT."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new BroadlinkPlugin(instanceId, config, host);
}
