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
    public void The_access_token_is_a_sensitive_field() =>
        factory.ConfigurationSchema.Single(field => field.Name == LgThinQConfig.AccessTokenKey).Sensitive.Should().BeTrue();
}
