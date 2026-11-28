using Reeve.PluginAbstractions;

namespace Reeve.Plugins.RtspCamera;

public sealed class RtspCameraPluginFactory : IPluginFactory
{
    public string PluginTypeId => "rtsp-camera";
    public string DisplayName => "RTSP Camera";
    public string Description =>
        "Names a camera by its RTSP URL and exposes it in Reeve as a Camera device. One instance is one "
      + "camera. The shared media plane does the whole media path, so it has to be deployed. Give it the "
      + "camera's ONVIF address as well and it can pan and tilt the camera.";
    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(CameraConfiguration.CameraNameKey, "Camera name",
            PluginConfigFieldType.Text, Required: true, Sensitive: false, DefaultValue: "",
            Description: "The name Reeve gives the device when it first appears, e.g. Terrace. The device "
                       + "keeps that name afterwards."),
        new PluginConfigField(CameraConfiguration.StreamUrlKey, "RTSP stream URL",
            PluginConfigFieldType.Text, Required: true, Sensitive: true, DefaultValue: "",
            Description: "e.g. rtsp://192.0.2.10:554/stream1. Put the login and the password in "
                       + "the separate fields below, not in the URL."),
        new PluginConfigField(CameraConfiguration.UsernameKey, "Username",
            PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: "",
            Description: "The camera login, if it requires authentication."),
        new PluginConfigField(CameraConfiguration.PasswordKey, "Password",
            PluginConfigFieldType.Password, Required: false, Sensitive: true, DefaultValue: "",
            Description: "The camera password. Keep it here rather than in the URL: it is stored "
                       + "separately and joined to the address only by whatever dials the camera."),

        new PluginConfigField(CameraConfiguration.OnvifHostKey, "ONVIF address",
            PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: null,
            Description: "Only for a camera that can pan and tilt: the address of its ONVIF service, e.g. "
                       + "192.0.2.10, the same one Frigate's onvif section names. Leave empty and the "
                       + "camera has no pan and tilt controls."),
        new PluginConfigField(CameraConfiguration.OnvifPortKey, "ONVIF port",
            PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: "",
            Description: "Leave empty for 8000, Frigate's default. Cameras differ — 80, 2020 and 8899 are common."),
        new PluginConfigField(CameraConfiguration.OnvifUsernameKey, "ONVIF username",
            PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: "",
            Description: "The camera's ONVIF account, if it requires one. It is often not the RTSP login."),
        new PluginConfigField(CameraConfiguration.OnvifPasswordKey, "ONVIF password",
            PluginConfigFieldType.Password, Required: false, Sensitive: true, DefaultValue: "",
            Description: "The ONVIF account's password. It never travels in clear: each request carries a "
                       + "one-time digest of it."),
    ];

    public IReadOnlyList<string> RequestedPermissions => [PluginPermissions.HttpOutbound];

    public IReadOnlyList<string> RequestedHosts =>
        [PluginHostTokens.FromConfig(CameraConfiguration.OnvifHostKey, PluginConfigHostMode.Host)];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        => new RtspCameraPlugin(instanceId, config, host);
}
