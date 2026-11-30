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
        var declared = Manifest().GetProperty("hosts").EnumerateArray().Select(h => h.GetString()!);

        new Zigbee2MqttPluginFactory().RequestedHosts.Should().BeEquivalentTo(declared);
    }

    [Fact]
    public void Every_config_host_token_reads_one_text_or_password_field_without_a_default()
    {
        IPluginFactory factory = new Zigbee2MqttPluginFactory();
        var tokens = factory.RequestedHosts.Where(h => h.StartsWith("config:", StringComparison.Ordinal)).ToList();
        tokens.Should().NotBeEmpty("the broker comes from the field the owner types it into");
        foreach (var token in tokens)
        {
            var key = token.Split(':')[1];
            var field = factory.ConfigurationSchema
                .Where(f => string.Equals(f.Name, key, StringComparison.OrdinalIgnoreCase))
                .Should().ContainSingle(because: "the host refuses a token naming no field or several").Subject;
            field.Type.Should().BeOneOf(PluginConfigFieldType.Text, PluginConfigFieldType.Password);
            field.DefaultValue.Should().BeNull("the host never fills a default into a field a token reads");
        }
    }

    [Fact]
    public void The_manifest_names_the_plugin_type_the_factory_registers()
        => Manifest().GetProperty("pluginTypeId").GetString()
            .Should().Be(new Zigbee2MqttPluginFactory().PluginTypeId);
}
