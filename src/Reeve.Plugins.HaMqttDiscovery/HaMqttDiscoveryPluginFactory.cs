using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HaMqttDiscovery;

public sealed class HaMqttDiscoveryPluginFactory : IPluginFactory
{
    public string PluginTypeId => "ha-mqtt-discovery";
    public string DisplayName => "Home Assistant MQTT Discovery";
    public string Description => "Automatically discovers devices via the Home Assistant MQTT Auto Discovery protocol (homeassistant/+/+/config). Compatible with ESPHome, Tasmota, Shelly, and thousands of other HA-compatible devices.";
    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyList<string> RequestedPermissions => [PluginPermissions.MqttOutbound, PluginPermissions.Settings];

    public IReadOnlyList<string> RequestedHosts => [PluginHostTokens.FromConfig("Host", PluginConfigHostMode.Host)];

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField("Host", "MQTT Host", PluginConfigFieldType.Text, Required: true, Sensitive: false, DefaultValue: null, Description: "Hostname or IP address of the MQTT broker your devices publish to, e.g. 192.168.1.20, with no port: that goes in the field below."),
        new PluginConfigField("Port", "MQTT Port", PluginConfigFieldType.Integer, Required: false, Sensitive: false, DefaultValue: null, Description: "TCP port of the MQTT broker. Leave empty for 1883, or 8883 with TLS."),
        new PluginConfigField("DiscoveryPrefix", "Discovery Prefix", PluginConfigFieldType.Text, Required: true, Sensitive: false, DefaultValue: "homeassistant", Description: "The MQTT topic prefix used for HA Auto Discovery (default: homeassistant)."),
        new PluginConfigField("RetainedConfigSettleSeconds", "Retained Config Settle Seconds", PluginConfigFieldType.Integer, Required: false, Sensitive: false, DefaultValue: "2", Description: "Quiet period before first-time retained discovery configs are assigned channel numbers."),
        new PluginConfigField("RetainedConfigSettleMaximumSeconds", "Retained Config Settle Maximum Seconds", PluginConfigFieldType.Integer, Required: false, Sensitive: false, DefaultValue: "30", Description: "Maximum time a device waits for its retained config burst to settle, counted from its first buffered config."),
        new PluginConfigField("Username", "Username", PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: null, Description: "Optional MQTT username."),
        new PluginConfigField("Password", "Password", PluginConfigFieldType.Password, Required: false, Sensitive: true, DefaultValue: null, Description: "Optional MQTT password."),
        new PluginConfigField("UseTls", "Broker uses TLS", PluginConfigFieldType.Boolean, Required: false, Sensitive: false, DefaultValue: "false", Description: "Turn on only if your broker speaks TLS. Its certificate is checked against this server's trust store, or against the CA file below."),
        new PluginConfigField("CaFile", "CA file", PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: null, Description: "Optional path, on the Reeve server, to the certificate authority your broker's certificate chains to. Used only with TLS; empty means the system trust store."),
        new PluginConfigField("UseMqtt5", "Use MQTT 5", PluginConfigFieldType.Boolean, Required: false, Sensitive: false, DefaultValue: "false", Description: "Speak MQTT 5 to the broker. Needed for the command expiry below to reach the wire."),
        new PluginConfigField("CommandExpirySeconds", "Command expiry seconds", PluginConfigFieldType.Integer, Required: false, Sensitive: false, DefaultValue: "60", Description: "How long the broker keeps an undelivered command before dropping it (MQTT 5 only); 0 disables it."),
        new PluginConfigField(HaCommandTopicPolicy.ConfigKey, "Allowed command topics", PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: HaCommandTopicPolicy.DefaultValue, Description: "Topic patterns a device's command topics must match, separated by commas or line breaks; a topic that matches none is not used and its command is not offered. Matching is case-sensitive and covers the whole topic. * matches any characters, / included (* alone allows every topic); + fills one whole level (a/+/set); # fills the last level and matches its parent and everything below (a/#). Empty means *; a lone comma allows no topic. Topics starting with $, holding control or invisible format characters, discovery config topics and <prefix>/status are never used. Example: zigbee2mqtt/+/set, cmnd/#"),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new HaMqttDiscoveryPlugin(instanceId, config, host);
}
