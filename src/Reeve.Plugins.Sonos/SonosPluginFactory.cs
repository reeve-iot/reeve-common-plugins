using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Plugins.Sonos;

public sealed class SonosPluginFactory : IPluginFactory
{
    internal const string DiscoveryModeKey = "DiscoveryMode";
    internal const string DiscoveryModeBoth = "Both";
    internal const string DiscoveryModeStaticOnly = "StaticOnly";
    internal const string ScanIntervalKey = "ScanIntervalMinutes";
    internal const string PollIntervalKey = "PollIntervalSeconds";
    internal const string StaticSpeakersKey = "StaticSpeakers";

    public string PluginTypeId => "sonos";
    public string DisplayName => "Sonos";
    public string Description =>
        "Discovers Sonos speakers over SSDP or from a static list and exposes each room as a canonical media player: " +
        "playback, volume, mute, seek, line-in and TV inputs and Sonos favourites, read by polling over UPnP.";
    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyList<string> RequestedPermissions => [PluginPermissions.HttpOutbound];
    public IReadOnlyList<string> RequestedHosts => ["*"];

    public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers =>
    [
        new PluginDiscoveryMatcher(
            Type: "ssdp",
            Criteria: new Dictionary<string, string>
            {
                ["serviceType"] = SonosSpeakerDescription.ZonePlayerDeviceType,
            },
            Prefill: null),
    ];

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(DiscoveryModeKey, "Discovery mode", PluginConfigFieldType.Select,
            Required: true, Sensitive: false, DefaultValue: DiscoveryModeBoth,
            Description: "Whether the plugin scans the network with SSDP in addition to the static speakers.")
        {
            Options =
            [
                new PluginConfigFieldOption(DiscoveryModeBoth, "SSDP scan and static speakers"),
                new PluginConfigFieldOption(DiscoveryModeStaticOnly, "Static speakers only"),
            ],
        },
        new PluginConfigField(ScanIntervalKey, "Discovery interval (min)", PluginConfigFieldType.Integer,
            Required: true, Sensitive: false, DefaultValue: "5",
            Description: "How often the plugin looks for speakers: an SSDP search when the scan is on, and the households of the static speakers."),
        new PluginConfigField(PollIntervalKey, "Poll interval (s)", PluginConfigFieldType.Integer,
            Required: false, Sensitive: false, DefaultValue: "10",
            Description: "How often each speaker is polled for its group, playback, track, volume and mute."),
        new PluginConfigField(StaticSpeakersKey, "Static speakers", PluginConfigFieldType.Text,
            Required: false, Sensitive: false, DefaultValue: "",
            Description: "Optional comma-separated speaker addresses (e.g. 192.0.2.50) for a network SSDP multicast does not cross. One speaker is enough: the plugin reads the rest of its household from it."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new SonosPlugin(instanceId, config, host);
}
