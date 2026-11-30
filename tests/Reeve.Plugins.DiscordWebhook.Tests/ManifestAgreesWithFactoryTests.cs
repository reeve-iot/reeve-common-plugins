using System.Text.Json;
using AwesomeAssertions;

namespace Reeve.Plugins.DiscordWebhook.Tests;

public sealed class ManifestAgreesWithFactoryTests
{
    private readonly DiscordWebhookPluginFactory factory = new();

    private static JsonElement Manifest()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "reeve-plugin.json");
        File.Exists(path).Should().BeTrue("the test project links the shipped manifest into its output ({0})", path);
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement;
    }

    [Fact]
    public void The_plugin_type_id_matches_the_factory() =>
        Manifest().GetProperty("pluginTypeId").GetString().Should().Be(factory.PluginTypeId);

    [Fact]
    public void The_dll_asset_name_matches_the_assembly() =>
        Manifest().GetProperty("dllAssetName").GetString()
            .Should().Be(typeof(DiscordWebhookPluginFactory).Assembly.GetName().Name + ".dll");

    [Fact]
    public void The_manifest_declares_exactly_the_permissions_the_factory_requests() =>
        Manifest().GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("code").GetString())
            .Should().BeEquivalentTo(factory.RequestedPermissions);

    [Fact]
    public void The_manifest_hosts_and_the_factory_hosts_are_the_same_set() =>
        Manifest().GetProperty("hosts").EnumerateArray().Select(h => h.GetString())
            .Should().BeEquivalentTo(factory.RequestedHosts);
}
