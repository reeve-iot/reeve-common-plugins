using Reeve.PluginAbstractions;

namespace Reeve.Plugins.UniFiProtect;

public sealed class UniFiProtectPluginFactory : IPluginFactory
{
    public string PluginTypeId => "unifi-protect";
    public string DisplayName => "UniFi Protect";

    public string Description =>
        "Reads a UniFi Protect console through its official integration API and exposes its cameras, doorbells, "
      + "floodlights and sensors as Reeve devices. One instance is one console.";

    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(ProtectConfiguration.ControllerUrlKey, "Console URL", PluginConfigFieldType.Text,
            Required: true, Sensitive: false, DefaultValue: null,
            Description: "The https address of the UniFi console that runs Protect, e.g. https://192.0.2.1"),
        new PluginConfigField(ProtectConfiguration.ApiKeyKey, "API key", PluginConfigFieldType.Password,
            Required: true, Sensitive: true, DefaultValue: null,
            Description: "An API key of the console (Settings > Control Plane > Integrations > Create New API Key)."),
        new PluginConfigField(ProtectConfiguration.PinnedCertKey, "Pinned cert SHA-256", PluginConfigFieldType.Text,
            Required: false, Sensitive: false, DefaultValue: null,
            Description: "SHA-256 thumbprint of the console's TLS certificate. Needed for the default "
                       + "self-signed certificate."),
    ];

    public IReadOnlyList<string> RequestedPermissions => [PluginPermissions.HttpOutbound];

    public IReadOnlyList<string> RequestedHosts =>
        [PluginHostTokens.FromConfig(ProtectConfiguration.ControllerUrlKey, PluginConfigHostMode.Url)];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        => new UniFiProtectPlugin(instanceId, config, host);
}
