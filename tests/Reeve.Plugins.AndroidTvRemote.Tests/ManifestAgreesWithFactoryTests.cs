using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.AndroidTvRemote.Tests;

public sealed class ManifestAgreesWithFactoryTests
{
    private static readonly JsonElement Manifest =
        JsonElement.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "reeve-plugin.json")));

    private static readonly IPluginFactory Factory = new AndroidTvRemotePluginFactory();

    [Fact]
    public void The_type_and_the_assembly_are_the_ones_the_host_loads()
    {
        Manifest.GetProperty("pluginTypeId").GetString().Should().Be(Factory.PluginTypeId);
        Manifest.GetProperty("dllAssetName").GetString().Should().Be(Path.GetFileName(typeof(AndroidTvRemotePluginFactory).Assembly.Location));
    }

    [Fact]
    public void The_operator_grants_what_the_factory_requests()
    {
        Manifest.GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("code").GetString())
            .Should().BeEquivalentTo(Factory.RequestedPermissions);
        Manifest.TryGetProperty("hosts", out _).Should().Be(Factory.RequestedHosts.Count > 0);
    }

    [Fact]
    public void Only_the_pairing_is_a_secret()
    {
        Factory.ConfigurationSchema.Where(field => field.Sensitive).Select(field => field.Name)
            .Should().Equal(AndroidTvRemoteSettings.CertificateKey);
    }

    [Fact]
    public void A_discovered_TV_brings_its_own_address()
    {
        var matcher = new AndroidTvRemotePluginFactory().DiscoveryMatchers.Single();

        matcher.Prefill.Should().ContainKey("host").WhoseValue.Should().StartWith("$candidate.metadata.",
            "Reeve fills in only values that name a metadata field of the discovered device");
    }
}
