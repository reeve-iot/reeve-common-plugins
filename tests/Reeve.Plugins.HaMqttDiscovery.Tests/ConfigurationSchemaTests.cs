namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class ConfigurationSchemaTests
{
    [Fact]
    public async Task An_instance_saved_from_the_schema_with_TLS_on_connects_over_TLS_on_the_TLS_port()
    {
        var config = new HaMqttDiscoveryPluginFactory().ConfigurationSchema
            .Where(field => field.DefaultValue is not null)
            .ToDictionary(field => field.Name, field => field.DefaultValue!);
        config["Host"] = "broker.local";
        config["UseTls"] = "true";

        var harness = await PluginHarness.StartAsync(config);

        harness.Options!.UseTls.Should().BeTrue();
        harness.Options.Port.Should().Be(8883, "the schema writes no port, so the TLS default applies");
    }
}
