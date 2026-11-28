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
        var declared = Manifest().GetProperty("hosts").EnumerateArray().Select(h => h.GetString()!);

        new FrigateEventsPluginFactory().RequestedHosts.Should().BeEquivalentTo(declared);
    }

    [Fact]
    public void Every_config_host_token_reads_one_text_or_password_field_without_a_default()
    {
        IPluginFactory factory = new FrigateEventsPluginFactory();
        var tokens = factory.RequestedHosts.Where(h => h.StartsWith("config:", StringComparison.Ordinal)).ToList();
        tokens.Should().NotBeEmpty("the plugin must request its host from a config field, not \"*\"");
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
