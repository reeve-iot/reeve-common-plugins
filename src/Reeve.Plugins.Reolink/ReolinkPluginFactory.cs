using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Reolink;

public sealed class ReolinkPluginFactory : IPluginFactory
{
    public string PluginTypeId => "reolink";
    public string DisplayName => "Reolink";
    public string Description =>
        "Connects to one Reolink camera, doorbell or recorder over its local HTTP API and exposes every channel as a "
      + "Camera device with its motion, detections, lights, zoom and presets, and its siren as a Siren device. The "
      + "shared media plane pulls the picture over RTSP, so it has to be deployed.";
    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(ReolinkConfig.HostKey, "Address",
            PluginConfigFieldType.Text, Required: true, Sensitive: false, DefaultValue: null,
            Description: "The address of the camera, doorbell or recorder, e.g. 192.0.2.10: a host name or IP "
                       + "address only, without http://, port or path."),
        new PluginConfigField(ReolinkConfig.UsernameKey, "Username",
            PluginConfigFieldType.Text, Required: true, Sensitive: false, DefaultValue: "admin",
            Description: "An account on the device. Changing settings needs an administrator account."),
        new PluginConfigField(ReolinkConfig.PasswordKey, "Password",
            PluginConfigFieldType.Password, Required: true, Sensitive: true, DefaultValue: "",
            Description: "The password of that account."),
        new PluginConfigField(ReolinkConfig.UseHttpsKey, "Use HTTPS",
            PluginConfigFieldType.Boolean, Required: false, Sensitive: false, DefaultValue: "false",
            Description: "Talk to the device over HTTPS instead of HTTP. The matching port has to be enabled on "
                       + "the device, under Network, Advanced, Port settings."),
        new PluginConfigField(ReolinkConfig.PortKey, "Port",
            PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: "",
            Description: "The HTTP or HTTPS port of the device. Leave empty for 80, or 443 with HTTPS."),
        new PluginConfigField(ReolinkConfig.CertificateSha256Key, "Certificate fingerprint",
            PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: "",
            Description: "With HTTPS: the SHA-256 fingerprint of the device's certificate. A Reolink device signs "
                       + "its own certificate, so HTTPS works only with its fingerprint here."),
        new PluginConfigField(ReolinkConfig.RtspPortKey, "RTSP port",
            PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: "",
            Description: "The RTSP port the media plane pulls the picture from. Leave empty for 554."),
        new PluginConfigField(ReolinkConfig.StreamKey, "Stream",
            PluginConfigFieldType.Select, Required: false, Sensitive: false, DefaultValue: ReolinkConfig.MainStream,
            Description: "Which stream Reeve shows: the full-resolution main stream or the lighter sub stream.")
        {
            Options =
            [
                new PluginConfigFieldOption(ReolinkConfig.MainStream, "Main (clear)"),
                new PluginConfigFieldOption(ReolinkConfig.SubStream, "Sub (fluent)"),
            ],
        },
    ];

    public IReadOnlyList<string> RequestedPermissions => [PluginPermissions.HttpOutbound];

    public IReadOnlyList<string> RequestedHosts =>
        [PluginHostTokens.FromConfig(ReolinkConfig.HostKey, PluginConfigHostMode.Host)];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        => new ReolinkPlugin(instanceId, config, host);
}
