using System.Text.Json;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.UniFiProtect.Tests;

public sealed class ManifestAgreesWithFactoryTests
{
    private static JsonElement Manifest()
        => JsonElement.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "reeve-plugin.json")));

    [Fact]
    public void The_manifest_declares_exactly_the_permissions_and_hosts_the_factory_requests()
    {
        var factory = new UniFiProtectPluginFactory();

        Manifest().GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("code").GetString())
            .Should().BeEquivalentTo(factory.RequestedPermissions);
        Manifest().GetProperty("hosts").EnumerateArray().Select(h => h.GetString())
            .Should().BeEquivalentTo(factory.RequestedHosts);
    }

    [Fact]
    public void The_assembly_the_manifest_names_holds_one_factory_with_the_manifest_type_id()
    {
        using var harness = new PluginHarnessScope();

        var factory = harness.Harness.LoadFactory(PluginDll.Path);

        Path.GetFileName(PluginDll.Path).Should().Be(Manifest().GetProperty("dllAssetName").GetString());
        factory.PluginTypeId.Should().Be(Manifest().GetProperty("pluginTypeId").GetString());
        factory.ConfigurationSchema.Where(field => field.Sensitive).Select(field => field.Name)
            .Should().Equal(ProtectConfiguration.ApiKeyKey);
    }

    [Fact]
    public void The_host_token_follows_the_console_address_field()
        => new UniFiProtectPluginFactory().RequestedHosts.Should().Equal(
            PluginHostTokens.FromConfig(ProtectConfiguration.ControllerUrlKey, PluginConfigHostMode.Url));

    private sealed class PluginHarnessScope : IDisposable
    {
        public PluginHarness Harness { get; } = new();

        public void Dispose() => Harness.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
