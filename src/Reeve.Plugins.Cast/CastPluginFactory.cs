using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Cast;

public sealed class CastPluginFactory : IPluginFactory
{
    public string PluginTypeId => "cast";
    public string DisplayName => "Google Cast";
    public string Description => "Discovers and controls Google Cast targets (Chromecast, Nest, Cast-enabled TVs) as canonical media players over the CASTV2 protocol.";
    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField("MdnsEnabled", "mDNS Enabled", PluginConfigFieldType.Boolean, Required: true, Sensitive: false, DefaultValue: "true", Description: "Enable automatic discovery of Google Cast devices on the local network."),
        new PluginConfigField("MdnsScanIntervalMinutes", "mDNS Scan Interval (min)", PluginConfigFieldType.Integer, Required: true, Sensitive: false, DefaultValue: "5", Description: "How often to re-browse _googlecast._tcp for new/changed devices."),
        new PluginConfigField("StaticDevices", "Static Devices", PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: "", Description: "Optional comma-separated host:port list for devices on a VLAN where mDNS does not propagate (port defaults to 8009)."),
        new PluginConfigField("HeartbeatSeconds", "Heartbeat (s)", PluginConfigFieldType.Integer, Required: false, Sensitive: false, DefaultValue: "5", Description: "PING interval; dead-socket detection at ~3 missed PONGs."),
        new PluginConfigField("AllowUnverifiedDevices", "Allow Unverified Devices", PluginConfigFieldType.Boolean, Required: false, Sensitive: false, DefaultValue: "false", Description: "Also connect to receivers that fail Cast device authentication (not certified Google Cast hardware). Anyone on the network can then pose as a Cast device."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new CastPlugin(instanceId, config, host);
}
