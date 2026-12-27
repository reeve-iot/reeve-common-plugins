using AwesomeAssertions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Plugins.HomeKitController.IntegrationTests;

public sealed class PortLookupTests(AdvertisingSimulatorFixture simulator) : IClassFixture<AdvertisingSimulatorFixture>
{
    [Fact]
    public async Task Without_a_port_the_accessory_is_found_over_mdns_before_and_after_pairing()
    {
        simulator.SkipIfUnavailable();
        await using var host = new HomeKitTestHost();
        await host.StartAsync(simulator.AdvertisedAddress, port: string.Empty);

        var result = await host.PairAsync(HapSimulatorFixture.SetupCode);
        result.Should().BeOfType<ConfigFlowResult.Finish>("pairing answered {0}", result);
        await host.WaitUntilAsync(() => host.Sink.CanonicalStateChanges.Count > 0, "The first state after the port was looked up");

        host.Sink.Discovered.Should().NotBeEmpty();
    }
}
