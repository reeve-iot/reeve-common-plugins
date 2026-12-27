using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Meross;

public sealed class MerossPluginFactory : IPluginFactory
{
    public string PluginTypeId => "meross";
    public string DisplayName => "Meross";

    public string Description =>
        "Controls one Meross device over the local network (HTTP on the device itself): plugs and switches with power " +
        "metering, bulbs and light strips, garage door openers, roller shutters, thermostats, and hubs with their " +
        "valves and sensors. The Meross cloud is never contacted.";

    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyList<string> RequestedPermissions => new[] { PluginPermissions.HttpOutbound };

    public IReadOnlyList<string> RequestedHosts { get; } =
        [PluginHostTokens.FromConfig(MerossConfig.HostKey, PluginConfigHostMode.Host)];

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(MerossConfig.HostKey, "Device address", PluginConfigFieldType.Text,
            Required: true, Sensitive: false, DefaultValue: null,
            Description: "IP address or host name of the Meross device, e.g. 192.0.2.20. Give the device a fixed address in your router."),

        new PluginConfigField(MerossConfig.KeyKey, "Device key", PluginConfigFieldType.Password,
            Required: false, Sensitive: true, DefaultValue: null,
            Description: "The key the device signs its messages with: the key of the Meross account it was paired with. Leave empty for a device paired with an empty key."),

        new PluginConfigField(MerossConfig.PollIntervalKey, "Poll interval (s)", PluginConfigFieldType.Integer,
            Required: false, Sensitive: false, DefaultValue: "30",
            Description: "How often the device is asked for its state. Minimum 10 s; a lower value is raised to 10 s."),

        new PluginConfigField(MerossConfig.FriendlyNameKey, "Name", PluginConfigFieldType.Text,
            Required: false, Sensitive: false, DefaultValue: null,
            Description: "Optional name for the device. Empty = \"Meross\" and the model, e.g. \"Meross mss310\"."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new MerossPlugin(instanceId, config, host);
}
