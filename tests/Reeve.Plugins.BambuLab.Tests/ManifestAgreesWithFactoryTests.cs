using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.BambuLab.Tests;

public class ManifestAgreesWithFactoryTests
{
    private static JsonElement Manifest()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "reeve-plugin.json");
        if (!File.Exists(path))
        {
            path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
                "src", "Reeve.Plugins.BambuLab", "reeve-plugin.json");
        }

        File.Exists(path).Should().BeTrue("the manifest must be findable at '{0}'", path);
        return JsonElement.Parse(File.ReadAllText(path));
    }

    [Fact]
    public void The_manifest_declares_exactly_the_permissions_the_factory_requests()
    {
        var declared = Manifest().GetProperty("permissions").EnumerateArray()
            .Select(p => p.GetProperty("code").GetString()!)
            .ToList();

        declared.Should().BeEquivalentTo(((IPluginFactory)new BambuLabPluginFactory()).RequestedPermissions);
    }

    [Fact]
    public void The_manifest_declares_exactly_the_hosts_the_factory_requests()
    {
        var manifestHosts = Manifest().TryGetProperty("hosts", out var hosts)
            ? hosts.EnumerateArray().Select(h => h.GetString()!).ToList()
            : [];

        manifestHosts.Should().BeEquivalentTo(((IPluginFactory)new BambuLabPluginFactory()).RequestedHosts);
    }

    [Fact]
    public void The_assembly_name_matches_the_manifests_dll_asset_name()
    {
        Manifest().GetProperty("dllAssetName").GetString()
            .Should().Be(typeof(BambuLabPluginFactory).Assembly.GetName().Name + ".dll");
    }

    [Fact]
    public void The_plugin_type_id_matches_the_factory()
    {
        Manifest().GetProperty("pluginTypeId").GetString()
            .Should().Be(new BambuLabPluginFactory().PluginTypeId);
    }
}
