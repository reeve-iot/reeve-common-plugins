using System.Text.Json;
using AwesomeAssertions;
using Reeve.Plugins.MideaAc.Cloud;

namespace Reeve.Plugins.MideaAc.Tests;

public class ManifestAgreesWithFactoryTests
{
    private static JsonElement Manifest()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "reeve-plugin.json");
        if (!File.Exists(path))
        {
            path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
                "src", "Reeve.Plugins.MideaAc", "reeve-plugin.json");
        }

        File.Exists(path).Should().BeTrue("the manifest must be findable at '{0}'", path);
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement;
    }

    [Fact]
    public void The_manifest_declares_exactly_the_permissions_the_factory_requests()
    {
        var declared = Manifest().GetProperty("permissions").EnumerateArray()
            .Select(p => p.GetProperty("code").GetString()!)
            .ToList();

        declared.Should().BeEquivalentTo(new MideaAcPluginFactory().RequestedPermissions,
            "a permission in only one of the two is denied at runtime with no error anywhere");
    }

    [Fact]
    public void The_factory_declares_the_hosts_its_http_outbound_permission_requires()
    {
        var factory = new MideaAcPluginFactory();

        factory.RequestedPermissions.Should().Contain("http.outbound",
            "this test is meaningless if the permission is ever dropped");
        factory.RequestedHosts.Should().NotBeEmpty(
            "the loader rejects the ENTIRE factory when http.outbound comes with no hosts");
        factory.RequestedHosts.Should().Equal([MideaNetHomePlusCloud.Host],
            "the one endpoint is known, so declare it exactly rather than '*'");
    }

    [Fact]
    public void The_manifest_hosts_and_the_factory_hosts_are_the_same_set()
    {
        var manifestHosts = Manifest().GetProperty("hosts").EnumerateArray().Select(h => h.GetString()!);

        new MideaAcPluginFactory().RequestedHosts.Should().BeEquivalentTo(manifestHosts);
    }

    [Fact]
    public void Http_outbound_and_the_hosts_list_are_declared_together()
    {
        var manifest = Manifest();
        var requestsEgress = manifest.GetProperty("permissions").EnumerateArray()
            .Any(p => p.GetProperty("code").GetString() == "http.outbound");
        var hasHosts = manifest.TryGetProperty("hosts", out var hosts)
            && hosts.EnumerateArray().Any();

        hasHosts.Should().Be(requestsEgress);
    }

    [Fact]
    public void The_hosts_list_is_exactly_the_cloud_host_the_client_uses()
    {
        var hosts = Manifest().GetProperty("hosts").EnumerateArray()
            .Select(h => h.GetString()!)
            .ToList();

        hosts.Should().Equal([MideaNetHomePlusCloud.Host]);
        hosts.Should().NotContain("*");
    }

    [Fact]
    public void The_assembly_name_matches_the_manifests_dll_asset_name()
    {
        Manifest().GetProperty("dllAssetName").GetString()
            .Should().Be(typeof(MideaAcPluginFactory).Assembly.GetName().Name + ".dll");
    }

    [Fact]
    public void The_plugin_type_id_matches_the_factory()
    {
        Manifest().GetProperty("pluginTypeId").GetString()
            .Should().Be(new MideaAcPluginFactory().PluginTypeId,
                "it is also the OCI sub-repo name and the release-tag prefix");
    }
}
