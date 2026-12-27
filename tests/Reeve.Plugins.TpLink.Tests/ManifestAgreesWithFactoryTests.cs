using System.Text.Json;
using AwesomeAssertions;

namespace Reeve.Plugins.TpLink.Tests;

public sealed class ManifestAgreesWithFactoryTests
{
    private static JsonElement Manifest() => JsonElement.Parse(File.ReadAllText(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Reeve.Plugins.TpLink", "reeve-plugin.json")));

    [Fact]
    public void The_manifest_declares_exactly_the_permissions_and_hosts_the_factory_requests()
    {
        var factory = new TpLinkPluginFactory();

        Manifest().GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("code").GetString())
            .Should().BeEquivalentTo(factory.RequestedPermissions);
        Manifest().GetProperty("hosts").EnumerateArray().Select(h => h.GetString())
            .Should().BeEquivalentTo(factory.RequestedHosts);
    }

    [Fact]
    public void The_manifest_names_the_built_assembly_and_the_factorys_type_id()
    {
        Manifest().GetProperty("dllAssetName").GetString()
            .Should().Be(typeof(TpLinkPluginFactory).Assembly.GetName().Name + ".dll");
        Manifest().GetProperty("pluginTypeId").GetString().Should().Be(new TpLinkPluginFactory().PluginTypeId);
    }

    [Fact]
    public void The_account_is_declared_sensitive()
    {
        var schema = new TpLinkPluginFactory().ConfigurationSchema.ToDictionary(field => field.Name);

        schema[TpLinkConfig.EmailKey].Sensitive.Should().BeTrue();
        schema[TpLinkConfig.PasswordKey].Sensitive.Should().BeTrue();
    }
}
