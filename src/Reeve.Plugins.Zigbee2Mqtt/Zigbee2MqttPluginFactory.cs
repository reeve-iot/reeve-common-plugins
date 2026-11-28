using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Zigbee2Mqtt;

public sealed class Zigbee2MqttPluginFactory : IPluginFactory
{
    public string PluginTypeId => "zigbee2mqtt";
    public string DisplayName => "Zigbee2MQTT";
    public string Description => "Integrates with a Zigbee2MQTT instance over MQTT to discover and control Zigbee devices.";
    public PluginCategory Category => PluginCategory.Input;

    public const string HostKey = "Host";

    public IReadOnlyList<string> RequestedPermissions => new[] { PluginPermissions.MqttOutbound };

    public IReadOnlyList<string> RequestedHosts => [PluginHostTokens.FromConfig(HostKey, PluginConfigHostMode.Host)];

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(HostKey, "MQTT Host", PluginConfigFieldType.Text, Required: true, Sensitive: false, DefaultValue: null, Description: "Hostname or IP address of the MQTT broker your Zigbee2MQTT bridge publishes to, e.g. 192.168.1.20, with no port: that goes in the field below."),
        new PluginConfigField("Port", "MQTT Port", PluginConfigFieldType.Integer, Required: false, Sensitive: false, DefaultValue: null, Description: "TCP port of the MQTT broker. Leave empty for 1883, or 8883 with TLS."),
        new PluginConfigField("TopicPrefix", "Topic Prefix", PluginConfigFieldType.Text, Required: true, Sensitive: false, DefaultValue: "zigbee2mqtt", Description: "The topic prefix used by Zigbee2MQTT (e.g. zigbee2mqtt)."),
        new PluginConfigField("Username", "Username", PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: null, Description: "Optional MQTT username."),
        new PluginConfigField("Password", "Password", PluginConfigFieldType.Password, Required: false, Sensitive: true, DefaultValue: null, Description: "Optional MQTT password."),
        new PluginConfigField("UseTls", "Broker uses TLS", PluginConfigFieldType.Boolean, Required: false, Sensitive: false, DefaultValue: "false", Description: "Turn on only if your broker speaks TLS. Its certificate is checked against this server's trust store, or against the CA file below."),
        new PluginConfigField("CaFile", "CA file", PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: null, Description: "Optional path, on the Reeve server, to the certificate authority your broker's certificate chains to. Used only with TLS; empty means the system trust store."),
        new PluginConfigField("UseMqtt5", "Use MQTT 5", PluginConfigFieldType.Boolean, Required: false, Sensitive: false, DefaultValue: "false", Description: "Speak MQTT 5 to the broker. Needed for the command expiry below to reach the wire."),
        new PluginConfigField("CommandExpirySeconds", "Command expiry seconds", PluginConfigFieldType.Integer, Required: false, Sensitive: false, DefaultValue: "60", Description: "How long the broker keeps an undelivered command before dropping it (MQTT 5 only); 0 disables it."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new Zigbee2MqttPlugin(instanceId, config, host);
}
