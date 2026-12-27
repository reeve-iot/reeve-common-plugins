using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Plugins.DLNA;

public sealed class DlnaPluginFactory : IPluginFactory
{
    internal const string DiscoveryModeKey = "DiscoveryMode";
    internal const string DiscoveryModeBoth = "Both";
    internal const string DiscoveryModeStaticOnly = "StaticOnly";

    public string PluginTypeId => "dlna";
    public string DisplayName => "DLNA / UPnP AV (Media Renderers)";
    public string Description =>
        "Discovers and controls UPnP MediaRenderer:1 devices (smart TVs, AVRs, soundbars, network speakers) " +
        "as canonical media players over UPnP AV (SSDP discovery, AVTransport + RenderingControl SOAP, state polling).";
    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyList<string> RequestedPermissions => new[] { PluginPermissions.HttpOutbound };
    public IReadOnlyList<string> RequestedHosts => ["*"];

    public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers =>
    [
        new PluginDiscoveryMatcher(
            Type: "ssdp",
            Criteria: new Dictionary<string, string>
            {
                ["serviceType"] = "urn:schemas-upnp-org:device:MediaRenderer:1",
            },
            Prefill: null),
    ];

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(DiscoveryModeKey, "Discovery mode", PluginConfigFieldType.Select,
            Required: true, Sensitive: false, DefaultValue: DiscoveryModeBoth,
            Description: "Whether the plugin scans the network with SSDP in addition to the static renderers.")
        {
            Options =
            [
                new PluginConfigFieldOption(DiscoveryModeBoth, "SSDP scan and static renderers"),
                new PluginConfigFieldOption(DiscoveryModeStaticOnly, "Static renderers only"),
            ],
        },
        new PluginConfigField("ScanIntervalMinutes", "Scan interval (min)", PluginConfigFieldType.Integer,
            Required: true, Sensitive: false, DefaultValue: "5",
            Description: "How often this plugin sends its own M-SEARCH (when the SSDP scan is on) and tries the static renderers that are not connected."),
        new PluginConfigField("PollIntervalSeconds", "Poll interval (s)", PluginConfigFieldType.Integer,
            Required: false, Sensitive: false, DefaultValue: "10",
            Description: "How often the plugin polls each renderer for its transport, track, volume and mute state."),
        new PluginConfigField("StaticRenderers", "Static renderers", PluginConfigFieldType.Text,
            Required: false, Sensitive: false, DefaultValue: "",
            Description: "Optional comma-separated list of UPnP device-description URLs (e.g. http://192.0.2.50:8200/rootDesc.xml) for renderers on a VLAN where SSDP multicast does not propagate."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new DlnaPlugin(instanceId, config, host);
}
