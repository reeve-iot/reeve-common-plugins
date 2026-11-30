using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.RtspCamera.Tests;

public class ManifestTests
{
    private static JsonElement Manifest()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "reeve-plugin.json");
        File.Exists(path).Should().BeTrue(because: $"the manifest must be copied to the build output ({path})");
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement;
    }

    [Fact]
    public void Plugin_type_id_matches_the_factory()
    {
        Manifest().GetProperty("pluginTypeId").GetString()
            .Should().Be(new RtspCameraPluginFactory().PluginTypeId);
    }

    [Fact]
    public void Dll_asset_name_matches_the_assembly()
    {
        Manifest().GetProperty("dllAssetName").GetString()
            .Should().Be(Path.GetFileName(typeof(RtspCameraPlugin).Assembly.Location));
    }

    [Fact]
    public void Permissions_mirror_the_factory()
    {
        var declared = Manifest().GetProperty("permissions").EnumerateArray()
            .Select(e => e.GetProperty("code").GetString()).ToArray();

        declared.Should().BeEquivalentTo(new RtspCameraPluginFactory().RequestedPermissions);
    }

    [Fact]
    public void Declares_the_input_capability_and_nothing_else()
    {
        Manifest().GetProperty("capabilities").EnumerateArray().Select(e => e.GetString())
            .Should().BeEquivalentTo("input");
    }

    [Fact]
    public void Hosts_mirror_the_factory()
    {
        var declared = Manifest().GetProperty("hosts").EnumerateArray().Select(e => e.GetString());

        declared.Should().BeEquivalentTo(((IPluginFactory)new RtspCameraPluginFactory()).RequestedHosts);
    }

    [Fact]
    public void Every_config_host_token_reads_one_text_or_password_field_without_a_default()
    {
        IPluginFactory factory = new RtspCameraPluginFactory();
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
    public void Deploys_no_workload()
    {
        Manifest().TryGetProperty("deployment", out _).Should().BeFalse();
    }

    [Fact]
    public void Version_and_hash_stay_placeholders_in_the_repo()
    {
        var manifest = Manifest();
        manifest.GetProperty("version").GetString().Should().Be("REPLACED_BY_CI");
        manifest.GetProperty("sha256").GetString().Should().Be("REPLACED_BY_CI");
    }
}
