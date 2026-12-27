using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.Plugins.Onvif.Discovery;

namespace Reeve.Plugins.Onvif;

public sealed class OnvifPluginFactory : IPluginFactory
{
    public string PluginTypeId => "onvif";
    public string DisplayName => "ONVIF Camera";
    public string Description =>
        "Connects to one ONVIF camera by its address and sign-in, finds its stream itself and exposes it as a Camera "
      + "device with motion, detections, pan, tilt, zoom and presets, plus its tamper detection, digital inputs and relay "
      + "outputs. The shared media plane pulls the picture over RTSP, so it has to be deployed.";
    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers =>
    [
        new PluginDiscoveryMatcher(
            Type: null,
            Criteria: new Dictionary<string, string> { ["serviceType"] = WsDiscovery.CameraType },
            Prefill: new Dictionary<string, string>
            {
                [OnvifConfig.HostKey] = "$candidate.metadata.address",
                [OnvifConfig.PortKey] = "$candidate.metadata.port",
            }),
    ];

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(OnvifConfig.HostKey, "Address",
            PluginConfigFieldType.Text, Required: true, Sensitive: false, DefaultValue: null,
            Description: "The address of the camera, e.g. 192.0.2.10: a host name or IP address only, without http://, "
                       + "port or path."),
        new PluginConfigField(OnvifConfig.PortKey, "ONVIF port",
            PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: "",
            Description: "Leave empty for 80. Cameras differ; 2020, 8000, 8080 and 8899 are common."),
        new PluginConfigField(OnvifConfig.UsernameKey, "Username",
            PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: "",
            Description: "The ONVIF account of the camera. Many cameras keep ONVIF accounts apart from the web login, and "
                       + "have ONVIF turned off until you enable it there."),
        new PluginConfigField(OnvifConfig.PasswordKey, "Password",
            PluginConfigFieldType.Password, Required: false, Sensitive: true, DefaultValue: "",
            Description: "The password of that account. ONVIF requests carry a one-time digest of it, never the password."),
        new PluginConfigField(OnvifConfig.ProfileKey, "Media profile",
            PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: "",
            Description: "Which of the camera's streams Reeve shows, by the name or token of its media profile. Leave empty "
                       + "for the largest H.264 one. The health of the instance lists the profiles."),
    ];

    public IReadOnlyList<string> RequestedPermissions => [PluginPermissions.HttpOutbound, PluginPermissions.Storage];

    public IReadOnlyList<string> RequestedHosts =>
        [PluginHostTokens.FromConfig(OnvifConfig.HostKey, PluginConfigHostMode.Host)];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        => new OnvifPlugin(instanceId, config, host);
}
