using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Notifications.Tests;

public sealed class ManifestAgreesWithFactoryTests
{
    private static JsonElement Manifest()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "reeve-plugin.json");
        File.Exists(path).Should().BeTrue("the test project links the shipped manifest into its output ({0})", path);
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement;
    }

    [Fact]
    public void The_plugin_type_id_matches_the_factory() =>
        Manifest().GetProperty("pluginTypeId").GetString().Should().Be(new NotificationsPluginFactory().PluginTypeId);

    [Fact]
    public void The_dll_asset_name_matches_the_assembly() =>
        Manifest().GetProperty("dllAssetName").GetString()
            .Should().Be(typeof(NotificationsPluginFactory).Assembly.GetName().Name + ".dll");

    [Fact]
    public void The_manifest_declares_exactly_the_permissions_the_factory_requests() =>
        Manifest().GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("code").GetString())
            .Should().BeEquivalentTo(new NotificationsPluginFactory().RequestedPermissions);

    [Fact]
    public void The_manifest_hosts_and_the_factory_hosts_are_the_same_set() =>
        Manifest().GetProperty("hosts").EnumerateArray().Select(h => h.GetString())
            .Should().BeEquivalentTo(((IPluginFactory)new NotificationsPluginFactory()).RequestedHosts);

    [Fact]
    public void Every_config_host_token_reads_one_text_or_password_field_without_a_default()
    {
        IPluginFactory factory = new NotificationsPluginFactory();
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
}
