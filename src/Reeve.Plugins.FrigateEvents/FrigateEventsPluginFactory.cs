using Reeve.PluginAbstractions;
using Reeve.Plugins.FrigateEvents.Frigate;

namespace Reeve.Plugins.FrigateEvents;

public sealed class FrigateEventsPluginFactory : IPluginFactory
{
    public const string TypeId = "frigate-events";

    public string PluginTypeId => TypeId;
    public string DisplayName => "Frigate detections";
    public string Description =>
        "Adds object detections, number plates and sounds from your own Frigate to a camera Reeve already "
      + "has. It creates no camera of its own — one instance per camera you want detections on.";
    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(CameraBinding.CameraDeviceIdKey, "Camera in Reeve",
            PluginConfigFieldType.Text, Required: true, Sensitive: false, DefaultValue: "",
            Description: "The id of the camera these detections belong to. Open that camera in Reeve and "
                       + "copy the id from the end of its address. The camera keeps serving its own picture; "
                       + "this only adds what Frigate sees to it."),

        new PluginConfigField(CameraEventFeedConfiguration.MqttHostKey, "Broker address",
            PluginConfigFieldType.Text, Required: true, Sensitive: false, DefaultValue: null,
            Description: "The address of the MQTT broker your Frigate publishes to, e.g. 192.0.2.30, with no "
                       + "port: that goes in the field below. This plugin reads everything from there; it "
                       + "never talks to the camera itself."),
        new PluginConfigField(CameraEventFeedConfiguration.CameraKeyKey, "Camera key in Frigate",
            PluginConfigFieldType.Text, Required: true, Sensitive: false, DefaultValue: "",
            Description: "The camera's key as it appears in your Frigate's configuration, e.g. terrace. It "
                       + "is the topic segment its detections arrive under, so it must match exactly."),
        new PluginConfigField(CameraEventFeedConfiguration.MqttPortKey, "Broker port",
            PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: "",
            Description: "Leave empty for 1883, the usual MQTT port. Use 8883 for a broker with TLS."),
        new PluginConfigField(CameraEventFeedConfiguration.MqttUsernameKey, "Broker username",
            PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: "",
            Description: "Only if your broker requires an account. This is the BROKER's account, not the "
                       + "camera's and not Frigate's."),
        new PluginConfigField(CameraEventFeedConfiguration.MqttPasswordKey, "Broker password",
            PluginConfigFieldType.Password, Required: false, Sensitive: true, DefaultValue: "",
            Description: "The broker password, if it requires an account."),
        new PluginConfigField(CameraEventFeedConfiguration.MqttUseTlsKey, "Broker uses TLS",
            PluginConfigFieldType.Boolean, Required: false, Sensitive: false, DefaultValue: "false",
            Description: "Turn on only if your broker speaks TLS. Its certificate is checked against this "
                       + "server's trust store, so a broker using a certificate authority of your own must "
                       + "have that authority installed here."),
        new PluginConfigField(CameraEventFeedConfiguration.UseMqtt5Key, "Use MQTT 5",
            PluginConfigFieldType.Boolean, Required: false, Sensitive: false, DefaultValue: "false",
            Description: "Speak MQTT 5 to the broker instead of 3.1.1. Turn on for a broker that accepts only version 5."),
        new PluginConfigField(CameraEventFeedConfiguration.TopicPrefixKey, "Topic prefix",
            PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: "",
            Description: "Leave empty for 'frigate', which is what Frigate uses unless it was changed. This "
                       + "is the first segment of every topic your Frigate publishes to."),

        new PluginConfigField(CameraEventFeedConfiguration.SoundDetectionKey, "Also report sounds",
            PluginConfigFieldType.Boolean, Required: false, Sensitive: false, DefaultValue: "false",
            Description: "Reports what the camera HEARS as well as what it sees — a dog, a smoke alarm, a "
                       + "baby crying. The baby monitor needs it. Your Frigate has to be listening first: give the stream the 'audio' "
                       + "role and list the sounds you care about under 'listen'. That runs a classifier on "
                       + "the sound continuously, so it costs CPU whether or not anything happens."),
        new PluginConfigField(CameraEventFeedConfiguration.ReportMotionKey, "Report motion",
            PluginConfigFieldType.Boolean, Required: false, Sensitive: false, DefaultValue: "false",
            Description: "Reports Frigate's motion onto the camera every 2 seconds while it lasts. "
                       + "Frigate needs motion.mqtt_off_delay set to about 5 seconds (its default is 30). "
                       + "Off by default."),
    ];

    public IReadOnlyList<string> RequestedPermissions => new[]
    {
        PluginPermissions.DevicesRead,
        PluginPermissions.DevicesEventsWrite,
    };

    public IReadOnlyList<string> RequestedDeviceTypes => ["Camera"];

    public IReadOnlyList<string> RequestedHosts => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        => new FrigateEventsPlugin(instanceId, config, host);
}
