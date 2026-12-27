using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.Sonos.Tests;
using Xunit;

namespace Reeve.Plugins.Sonos.IntegrationTests;

[Collection(SonosSimulatorCollection.Name)]
public sealed class SonosSsdpDiscoveryTests
{
    [Fact]
    public async Task Speakers_that_answer_the_multicast_search_are_found_without_any_configured_address()
    {
        Assert.SkipUnless(SonosSimulatorFixture.DockerAvailable(), "No Docker daemon is reachable.");
        Assert.SkipUnless(OperatingSystem.IsLinux(), "A container shares the network of the test host only on Linux.");

        await using var household = SonosSimulatorFixture.Simulator("--ssdp")
            .WithCreateParameterModifier(parameters => parameters.HostConfig!.NetworkMode = "host")
            .Build();
        await household.StartAsync();

        using var host = new SignallingHost();
        await using var harness = new PluginHarness();
        await harness.StartAsync(
            BuiltPlugin.Path, new Dictionary<string, string>(), host.With<IHttpEgress>(new UnguardedEgress()));

        await host.WhenAsync(sink => sink.CanonicalStateChanges.Select(c => c.DeviceSourceId).Distinct().Count() == 5);

        host.DeviceEventSink.Discovered.OfType<DiscoveredMediaPlayerDevice>().Select(d => d.FriendlyName)
            .Should().BeEquivalentTo("Living Room", "Kitchen", "Office", "Patio", "Bedroom");
    }
}
