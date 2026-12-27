using Reeve.PluginAbstractions;

namespace Reeve.Plugins.BambuLab;

public sealed class BambuLabPluginFactory : IPluginFactory
{
    public string PluginTypeId => "bambu-lab";

    public string DisplayName => "Bambu Lab";

    public string Description =>
        "Connects to a Bambu Lab 3D printer over its local MQTT interface and reports the print, the temperatures, " +
        "the fans, the chamber light, the filament system and the camera.";

    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(BambuLabConfigKeys.Host, "Printer address", PluginConfigFieldType.Text,
            Required: true, Sensitive: false, DefaultValue: null,
            Description: "Host name or IP address of the printer on the local network."),

        new PluginConfigField(BambuLabConfigKeys.Serial, "Serial number", PluginConfigFieldType.Text,
            Required: true, Sensitive: false, DefaultValue: null,
            Description: "The printer's serial number, as shown on its screen under Settings > Device."),

        new PluginConfigField(BambuLabConfigKeys.AccessCode, "Access code", PluginConfigFieldType.Password,
            Required: true, Sensitive: true, DefaultValue: null,
            Description: "The LAN access code, as shown on the printer's screen under Settings > WLAN or LAN Only Mode."),

        new PluginConfigField(BambuLabConfigKeys.CertificateSha256, "Certificate fingerprint", PluginConfigFieldType.Text,
            Required: false, Sensitive: false, DefaultValue: null,
            Description: "SHA-256 fingerprint of the printer's TLS certificate. Leave it empty at first: the plugin " +
                         "then reports the fingerprint the printer presents and connects only after you enter it here."),

        new PluginConfigField(BambuLabConfigKeys.Name, "Name", PluginConfigFieldType.Text,
            Required: false, Sensitive: false, DefaultValue: null,
            Description: "Name of the printer in Reeve. Defaults to 'Bambu Lab' followed by the serial number."),

        new PluginConfigField(BambuLabConfigKeys.Port, "MQTT port", PluginConfigFieldType.Integer,
            Required: false, Sensitive: false, DefaultValue: "8883",
            Description: "TCP port of the printer's MQTT interface."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new BambuLabPlugin(instanceId, config, host);
}
