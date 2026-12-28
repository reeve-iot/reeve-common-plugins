using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Reeve.Plugins.DenonAvr.Tests;

public class PluginHarnessTests
{
    private static string PluginDll()
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var repository = output.Parent!.Parent!.Parent!.Parent!.Parent!;
        return Path.Combine(repository.FullName, "src", "Reeve.Plugins.DenonAvr", "bin", output.Parent.Name, output.Name,
            "Reeve.Plugins.DenonAvr.dll");
    }

    [Fact]
    public async Task The_packed_assembly_starts_in_a_load_context_of_its_own_and_reports_the_receiver()
    {
        await using var harness = new PluginHarness();
        using var host = new FakePluginHostServices().With<IHttpEgress>(new RecordedReceiver("AVC-X3700H", 8080));

        var plugin = await harness.StartAsync(PluginDll(), TestHost.Config(), host);
        await ((IInputPlugin)plugin).TriggerResyncAsync(CancellationToken.None);

        host.DeviceEventSink.Discovered.Should().ContainSingle().Which.FriendlyName.Should().Be("Denon");
        host.DeviceEventSink.CanonicalStateChanges.Last().State.Should().BeOfType<MediaPlayerDevice>()
            .Which.Source.Should().Be("Apple TV");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task The_factory_asks_only_for_the_host_the_owner_typed()
    {
        await using var harness = new PluginHarness();
        var factory = harness.LoadFactory(PluginDll());

        factory.PluginTypeId.Should().Be("denonavr");
        factory.RequestedPermissions.Should().Equal(PluginPermissions.HttpOutbound);
        factory.RequestedHosts.Should().Equal("config:Host:host");
        factory.ConfigurationSchema.Should().Contain(f => f.Name == "Host" && f.Type == PluginConfigFieldType.Text && f.Required);
    }

    [Fact]
    public void A_discovered_receiver_brings_its_own_address()
    {
        var matcher = new DenonAvrPluginFactory().DiscoveryMatchers.Single();

        matcher.Prefill.Should().ContainKey("Host").WhoseValue.Should().StartWith("$candidate.metadata.",
            "Reeve fills in only values that name a metadata field of the discovered device");
    }
}
