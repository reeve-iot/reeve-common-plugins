using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.Onvif.Tests;

public class ManifestTests
{
    private static JsonElement Manifest()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "reeve-plugin.json");
        File.Exists(path).Should().BeTrue(because: $"the manifest must be copied to the build output ({path})");
        return JsonElement.Parse(File.ReadAllText(path));
    }

    [Fact]
    public void Plugin_type_id_matches_the_factory()
    {
        Manifest().GetProperty("pluginTypeId").GetString().Should().Be(new OnvifPluginFactory().PluginTypeId);
    }

    [Fact]
    public void Dll_asset_name_matches_the_assembly()
    {
        Manifest().GetProperty("dllAssetName").GetString()
            .Should().Be(Path.GetFileName(typeof(OnvifPlugin).Assembly.Location));
    }

    [Fact]
    public void Permissions_mirror_the_factory()
    {
        var declared = Manifest().GetProperty("permissions").EnumerateArray()
            .Select(e => e.GetProperty("code").GetString()).ToArray();

        declared.Should().BeEquivalentTo(new OnvifPluginFactory().RequestedPermissions);
    }

    [Fact]
    public void Hosts_mirror_the_factory()
    {
        var declared = Manifest().GetProperty("hosts").EnumerateArray().Select(e => e.GetString());

        declared.Should().BeEquivalentTo(((IPluginFactory)new OnvifPluginFactory()).RequestedHosts);
    }

    [Fact]
    public void The_host_token_reads_one_text_field_without_a_default()
    {
        IPluginFactory factory = new OnvifPluginFactory();
        var token = factory.RequestedHosts.Should().ContainSingle().Subject;
        token.Should().StartWith("config:", "the plugin must request its host from a config field, not \"*\"");

        var field = factory.ConfigurationSchema
            .Where(f => string.Equals(f.Name, token.Split(':')[1], StringComparison.OrdinalIgnoreCase))
            .Should().ContainSingle(because: "the host refuses a token naming no field or several").Subject;
        field.Type.Should().Be(PluginConfigFieldType.Text);
        field.DefaultValue.Should().BeNull("the host never fills a default into a field a token reads");
    }

    [Fact]
    public void Declares_the_input_capability_and_no_workload()
    {
        Manifest().GetProperty("capabilities").EnumerateArray().Select(e => e.GetString()).Should().BeEquivalentTo("input");
        Manifest().TryGetProperty("deployment", out _).Should().BeFalse();
    }

    [Fact]
    public void Version_and_hash_stay_placeholders_in_the_repo()
    {
        Manifest().GetProperty("version").GetString().Should().Be("REPLACED_BY_CI");
        Manifest().GetProperty("sha256").GetString().Should().Be("REPLACED_BY_CI");
    }
}
