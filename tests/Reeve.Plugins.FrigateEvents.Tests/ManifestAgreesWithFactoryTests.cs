using System.Text.Json;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.FrigateEvents.Tests;

public class ManifestAgreesWithFactoryTests
{
    private static JsonElement Manifest()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "reeve-plugin.json");
        if (!File.Exists(path))
        {
            path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
                "src", "Reeve.Plugins.FrigateEvents", "reeve-plugin.json");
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

        declared.Should().BeEquivalentTo(new FrigateEventsPluginFactory().RequestedPermissions,
            "a permission in only one of the two is denied at runtime with no error anywhere");
    }

    [Fact]
    public void The_manifest_device_types_and_the_factory_device_types_are_the_same_set()
    {
        var declared = Manifest().GetProperty("deviceTypes").EnumerateArray().Select(t => t.GetString()!);

        new FrigateEventsPluginFactory().RequestedDeviceTypes.Should().BeEquivalentTo(declared);
    }

    [Fact]
    public void The_manifest_hosts_and_the_factory_hosts_are_the_same_set()
    {
        var declared = Manifest().TryGetProperty("hosts", out var hosts)
            ? hosts.EnumerateArray().Select(h => h.GetString()!).ToList()
            : [];

        new FrigateEventsPluginFactory().RequestedHosts.Should().BeEquivalentTo(declared);
    }

    [Fact]
    public void The_manifest_names_the_assembly_the_factory_lives_in()
    {
        Manifest().GetProperty("dllAssetName").GetString()
            .Should().Be("Reeve.Plugins.FrigateEvents.dll");
        Manifest().GetProperty("pluginTypeId").GetString()
            .Should().Be(new FrigateEventsPluginFactory().PluginTypeId);
    }

    [Fact]
    public void The_registration_exports_the_factory()
        => new FrigateEventsPluginRegistration().GetPluginFactories()
            .Should().ContainSingle().Which.Should().BeOfType<FrigateEventsPluginFactory>();
}
