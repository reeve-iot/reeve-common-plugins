using System.Text.Json;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.LgThinQ.Tests;

public sealed class ManifestAgreesWithFactoryTests
{
    private static readonly JsonElement Manifest =
        JsonElement.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "reeve-plugin.json")));

    private readonly LgThinQPluginFactory factory = new();

    [Fact]
    public void The_manifest_declares_exactly_the_permissions_and_hosts_the_factory_requests()
    {
        Manifest.GetProperty("permissions").EnumerateArray().Select(entry => entry.GetProperty("code").GetString())
            .Should().BeEquivalentTo(factory.RequestedPermissions);
        Manifest.GetProperty("hosts").EnumerateArray().Select(entry => entry.GetString())
            .Should().BeEquivalentTo(factory.RequestedHosts);
        factory.RequestedPermissions.Should().OnlyContain(code => PluginPermissions.IsKnown(code));
    }

    [Fact]
    public void The_manifest_names_the_assembly_and_the_type_the_factory_has()
    {
        Manifest.GetProperty("dllAssetName").GetString().Should().Be(typeof(LgThinQPluginFactory).Assembly.GetName().Name + ".dll");
        Manifest.GetProperty("pluginTypeId").GetString().Should().Be(factory.PluginTypeId);
    }

    [Fact]
    public void The_token_and_the_api_key_are_required_secrets_without_a_default() =>
        factory.ConfigurationSchema.Where(field => field.Name is LgThinQConfig.AccessTokenKey or LgThinQConfig.ApiKeyKey)
            .Should().HaveCount(2).And.OnlyContain(field => field.Sensitive && field.Required && field.DefaultValue == null);
}
