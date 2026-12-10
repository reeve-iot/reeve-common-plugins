using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Plugins.ESPHome;

public sealed class EspHomePluginFactory : IPluginFactory
{
    public string PluginTypeId => "esphome";
    public string DisplayName => "ESPHome";
    public string Description => "Integrates with ESPHome devices using their native Protobuf API.";
    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField("MdnsEnabled", "mDNS Enabled", PluginConfigFieldType.Boolean, Required: true, Sensitive: false, DefaultValue: "true", Description: "Enable automatic discovery of ESPHome devices on the local network."),
        new PluginConfigField("MdnsScanIntervalMinutes", "mDNS Scan Interval (min)", PluginConfigFieldType.Integer, Required: true, Sensitive: false, DefaultValue: "5", Description: "How often to scan for new devices via mDNS."),
        new PluginConfigField("StaticHosts", "Static hosts", PluginConfigFieldType.LargeText, Required: false, Sensitive: false, DefaultValue: "", Description: "Manually connect to ESPHome devices that mDNS cannot reach — e.g. a Bluetooth proxy on another subnet/VLAN, a device on a routed network, or any deployment where the backend runs in a container. One entry per line (or comma-separated), formatted as host or host:port (default port 6053). Example: 192.0.2.70:6053"),
        new PluginConfigField("ExportUnknownDevices", "Export unknown devices", PluginConfigFieldType.Boolean, Required: false, Sensitive: false, DefaultValue: "false", Description: "When off (default), entities ESPHome cannot map to a known device type (e.g. an unrecognised diagnostic binary_sensor) are not imported as devices — they stay visible in the plugin's \"Observed devices\" view instead. Turn on to import them as raw 'Unknown' devices for debugging."),
    ];

    public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers =>
    [
        new PluginDiscoveryMatcher(
            Type: null,
            Criteria: new Dictionary<string, string> { ["oui"] = "18FE34" }),
    ];

    public IReadOnlyList<string> RequestedPermissions => new[] { PluginPermissions.Storage };

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new ESPHomePlugin(instanceId, config, host);
}
