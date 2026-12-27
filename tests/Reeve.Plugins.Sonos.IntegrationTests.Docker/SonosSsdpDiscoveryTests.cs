using AwesomeAssertions;
using Reeve.IntegrationTests;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.Sonos.Tests;
using Xunit;

namespace Reeve.Plugins.Sonos.IntegrationTests;

[Collection(SonosSimulatorCollection.Name)]
public sealed class SonosSsdpDiscoveryTests
{
    [Fact]
    public async Task A_speaker_that_answers_the_multicast_search_is_found_without_any_configured_address()
    {
        Assert.SkipUnless(DockerDaemon.IsReachable(), "No Docker daemon is reachable.");
        Assert.SkipUnless(OperatingSystem.IsLinux(), "A container shares the network of the test host only on Linux.");

        await using var household = SonosSimulatorFixture.Simulator("--ssdp", "--only", "RINCON_5E0053000301400")
            .WithCreateParameterModifier(parameters => parameters.HostConfig!.NetworkMode = "host")
            .Build();
        await household.StartAsync();

        using var host = new SignallingHost();
        await using var harness = new PluginHarness();
        await harness.StartAsync(
            BuiltPlugin.Path, new Dictionary<string, string>(), host.With<IHttpEgress>(new UnguardedEgress()));

        await host.WhenPublishedAsync("RINCON_5E0053000301400");

        host.DeviceEventSink.Discovered.OfType<DiscoveredMediaPlayerDevice>().Select(d => d.FriendlyName)
            .Should().BeEquivalentTo("Office");
    }
}
