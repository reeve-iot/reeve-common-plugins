using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Plugins.DenonAvr;

public sealed class DenonAvrPluginFactory : IPluginFactory
{
    internal const string HostKey = "Host";
    internal const string Zone2Key = "Zone2";
    internal const string Zone3Key = "Zone3";
    internal const string ShowAllSourcesKey = "ShowAllSources";
    internal const string UseTelnetKey = "UseTelnet";
    internal const string PollIntervalKey = "PollIntervalSeconds";

    public string PluginTypeId => "denonavr";
    public string DisplayName => "Denon and Marantz AV receivers";
    public string Description =>
        "Controls one Denon or Marantz network AV receiver over its local interface: power, volume, mute, source and " +
        "sound mode of the main zone, and power, volume, mute and source of zone 2 and zone 3.";
    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyList<string> RequestedPermissions => [PluginPermissions.HttpOutbound];
    public IReadOnlyList<string> RequestedHosts => [PluginHostTokens.FromConfig(HostKey, PluginConfigHostMode.Host)];

    public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers =>
    [
        new PluginDiscoveryMatcher(
            Type: "ssdp",
            Criteria: new Dictionary<string, string>
            {
                ["serviceType"] = "urn:schemas-denon-com:device:AiosDevice:1",
            },
            Prefill: new Dictionary<string, string> { [HostKey] = "$candidate.metadata.address" }),
    ];

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(HostKey, "Receiver address", PluginConfigFieldType.Text,
            Required: true, Sensitive: false, DefaultValue: null,
            Description: "The IP address or host name of the receiver, without a port, for example 192.0.2.40."),
        new PluginConfigField(Zone2Key, "Zone 2", PluginConfigFieldType.Boolean,
            Required: false, Sensitive: false, DefaultValue: "false",
            Description: "Adds zone 2 of the receiver as a media player of its own."),
        new PluginConfigField(Zone3Key, "Zone 3", PluginConfigFieldType.Boolean,
            Required: false, Sensitive: false, DefaultValue: "false",
            Description: "Adds zone 3 of the receiver as a media player of its own."),
        new PluginConfigField(ShowAllSourcesKey, "Show all sources", PluginConfigFieldType.Boolean,
            Required: false, Sensitive: false, DefaultValue: "false",
            Description: "Also lists the sources that are hidden in the receiver's own source menu."),
        new PluginConfigField(UseTelnetKey, "Pushed updates", PluginConfigFieldType.Boolean,
            Required: false, Sensitive: false, DefaultValue: "true",
            Description: "Keeps a telnet connection to the receiver so a change made on the receiver shows at once. " +
                "Many receivers accept only one such connection; turn this off when another controller needs it."),
        new PluginConfigField(PollIntervalKey, "Poll interval (s)", PluginConfigFieldType.Integer,
            Required: false, Sensitive: false, DefaultValue: "10",
            Description: "How often the plugin reads the receiver's state, from 2 to 3600 seconds."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new DenonAvrPlugin(instanceId, config, host);
}
