using System.Text.Json;
using AwesomeAssertions;

namespace Reeve.Plugins.Broadlink.Tests;

public sealed class ManifestAgreesWithFactoryTests
{
    private static JsonElement Manifest()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "Reeve.Plugins.Broadlink", "reeve-plugin.json");
        File.Exists(path).Should().BeTrue("the manifest must be findable at '{0}'", path);
        return JsonElement.Parse(File.ReadAllText(path));
    }

    [Fact]
    public void The_manifest_declares_exactly_the_permissions_the_factory_requests()
    {
        var declared = Manifest().GetProperty("permissions").EnumerateArray()
            .Select(p => p.GetProperty("code").GetString()!)
            .ToList();

        declared.Should().BeEquivalentTo(new BroadlinkPluginFactory().RequestedPermissions);
    }

    [Fact]
    public void Neither_the_manifest_nor_the_factory_asks_for_hosts()
    {
        Manifest().TryGetProperty("hosts", out _).Should().BeFalse();
        ((Reeve.PluginAbstractions.IPluginFactory)new BroadlinkPluginFactory()).RequestedHosts.Should().BeEmpty();
    }

    [Fact]
    public void The_assembly_name_matches_the_manifests_dll_asset_name()
    {
        Manifest().GetProperty("dllAssetName").GetString()
            .Should().Be(typeof(BroadlinkPluginFactory).Assembly.GetName().Name + ".dll");
    }

    [Fact]
    public void The_plugin_type_id_matches_the_factory()
    {
        Manifest().GetProperty("pluginTypeId").GetString().Should().Be(new BroadlinkPluginFactory().PluginTypeId);
    }
}
