using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.CSharpScript.Tests;

public sealed class ManifestTests
{
    private static JsonElement Manifest()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "reeve-plugin.json");
        File.Exists(path).Should().BeTrue("the test project links the shipped manifest into its output ({0})", path);
        return JsonElement.Parse(File.ReadAllText(path));
    }

    [Fact]
    public void The_dll_asset_name_matches_the_assembly() =>
        Manifest().GetProperty("dllAssetName").GetString()
            .Should().Be(typeof(CSharpScriptBlockFactory).Assembly.GetName().Name + ".dll");

    [Fact]
    public void The_manifest_requires_the_grant_the_block_needs_to_run_a_script() =>
        Manifest().GetProperty("permissions").EnumerateArray()
            .Should().ContainSingle(p => p.GetProperty("code").GetString() == PluginPermissions.WorkflowsScriptHost)
            .Which.GetProperty("required").GetBoolean().Should().BeTrue();
}
