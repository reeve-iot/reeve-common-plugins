using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Nut;

public sealed class NutPluginFactory : IPluginFactory
{
    public string PluginTypeId => "nut";
    public string DisplayName => "NUT UPS";

    public string Description =>
        "Reads a UPS through a Network UPS Tools (upsd) server and reports its power, voltage and battery.";

    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(NutConfigKeys.Host, "upsd host", PluginConfigFieldType.Text,
            Required: true, Sensitive: false, DefaultValue: null,
            Description: "Host name or address of the NUT server."),

        new PluginConfigField(NutConfigKeys.Port, "upsd port", PluginConfigFieldType.Integer,
            Required: false, Sensitive: false, DefaultValue: "3493",
            Description: "TCP port of upsd."),

        new PluginConfigField(NutConfigKeys.UpsName, "UPS name", PluginConfigFieldType.Text,
            Required: true, Sensitive: false, DefaultValue: null,
            Description: "The UPS name as LIST UPS returns it — the <ups> in upsc <ups>@<host>."),

        new PluginConfigField(NutConfigKeys.PollIntervalSeconds, "Poll interval (s)", PluginConfigFieldType.Integer,
            Required: false, Sensitive: false, DefaultValue: "10",
            Description: "Minimum 2 s; a lower value is raised to 2 s."),

        new PluginConfigField(NutConfigKeys.NominalPowerWatts, "Nominal power (W)", PluginConfigFieldType.Integer,
            Required: false, Sensitive: false, DefaultValue: null,
            Description: "Nominal real power from the nameplate. When set, it overrides the UPS's own ups.realpower.nominal."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new NutPlugin(instanceId, config, host);
}
