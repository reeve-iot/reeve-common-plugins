using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace Reeve.Plugins.SamsungTv.Tests;

public sealed class ManifestAgreesWithFactoryTests
{
    private static readonly SamsungTvPluginFactory Factory = new();

    private static JsonElement Manifest() =>
        JsonElement.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "reeve-plugin.json")));

    [Fact]
    public void The_manifest_declares_exactly_the_permissions_the_factory_requests()
    {
        Manifest().GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("code").GetString())
            .Should().BeEquivalentTo(Factory.RequestedPermissions);
    }

    [Fact]
    public void The_manifest_declares_exactly_the_hosts_the_factory_requests()
    {
        Manifest().GetProperty("hosts").EnumerateArray().Select(h => h.GetString())
            .Should().BeEquivalentTo(Factory.RequestedHosts);
    }

    [Fact]
    public void The_manifest_names_the_assembly_and_the_type_of_the_factory()
    {
        Manifest().GetProperty("dllAssetName").GetString()
            .Should().Be(typeof(SamsungTvPluginFactory).Assembly.GetName().Name + ".dll");
        Manifest().GetProperty("pluginTypeId").GetString().Should().Be(Factory.PluginTypeId);
    }
}
