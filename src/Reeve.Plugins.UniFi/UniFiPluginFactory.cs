using Reeve.PluginAbstractions;

namespace Reeve.Plugins.UniFi;

public sealed class UniFiPluginFactory : IPluginFactory
{
    public string PluginTypeId => "unifi";
    public string DisplayName => "UniFi";

    public string Description =>
        "Discovers network clients seen by a UniFi controller and surfaces them as discovery candidates (works across VLANs where mDNS cannot).";

    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyList<string> RequestedPermissions => new[] { PluginPermissions.HttpOutbound };

    public IReadOnlyList<string> RequestedHosts { get; } =
        [PluginHostTokens.FromConfig(UniFiPlugin.ControllerUrlKey, PluginConfigHostMode.Url)];

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(UniFiPlugin.ControllerUrlKey, "Controller URL", PluginConfigFieldType.Text,
            Required: true, Sensitive: false, DefaultValue: null,
            Description: "Base URL of the UniFi controller, e.g. https://192.168.1.1"),
        new PluginConfigField("ApiKey", "API Key", PluginConfigFieldType.Password,
            Required: true, Sensitive: true, DefaultValue: null,
            Description: "UniFi API key (Settings > Control Plane > Integrations > Create New API Key)."),
        new PluginConfigField("Site", "Site", PluginConfigFieldType.Text,
            Required: false, Sensitive: false, DefaultValue: "default",
            Description: "UniFi site name (usually 'default')."),
        new PluginConfigField("PinnedCertSha256", "Pinned cert SHA-256", PluginConfigFieldType.Text,
            Required: false, Sensitive: false, DefaultValue: null,
            Description: "SHA-256 thumbprint of the controller's TLS certificate. Required for the default self-signed certificate."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new UniFiPlugin(instanceId, config, host);
}
