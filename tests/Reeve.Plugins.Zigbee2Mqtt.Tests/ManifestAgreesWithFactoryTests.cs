using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public class ManifestAgreesWithFactoryTests
{
    private static JsonElement Manifest()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "Reeve.Plugins.Zigbee2Mqtt", "reeve-plugin.json");
        File.Exists(path).Should().BeTrue("the manifest must be findable at '{0}'", path);
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement;
    }

    [Fact]
    public void The_manifest_declares_exactly_the_permissions_the_factory_requests()
    {
        var declared = Manifest().GetProperty("permissions").EnumerateArray()
            .Select(p => p.GetProperty("code").GetString()!);

        declared.Should().BeEquivalentTo(new Zigbee2MqttPluginFactory().RequestedPermissions,
            "a permission in only one of the two is denied at runtime with no error anywhere");
    }

    [Fact]
    public void The_manifest_hosts_and_the_factory_hosts_are_the_same_set()
    {
        var declared = Manifest().TryGetProperty("hosts", out var hosts)
            ? hosts.EnumerateArray().Select(h => h.GetString()!).ToList()
            : [];

        new Zigbee2MqttPluginFactory().RequestedHosts.Should().BeEquivalentTo(declared);
    }

    [Fact]
    public void The_manifest_names_the_plugin_type_the_factory_registers()
        => Manifest().GetProperty("pluginTypeId").GetString()
            .Should().Be(new Zigbee2MqttPluginFactory().PluginTypeId);
}
