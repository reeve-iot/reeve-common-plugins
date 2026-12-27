using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.HomeKitController.IntegrationTests;

public sealed class PairingLifecycleTests(HapSimulatorFixture simulator) : IClassFixture<HapSimulatorFixture>
{
    [Fact]
    public async Task Pairing_survives_a_restart_and_unpairing_frees_the_accessory()
    {
        simulator.SkipIfUnavailable();
        using var shared = new FakePluginHostServices();

        await using (var first = new HomeKitTestHost(shared))
        {
            await first.StartAsync(simulator);

            (await first.PairAsync("111-22-333")).Should().BeOfType<ConfigFlowResult.Retry>();
            (await simulator.IsPairedAsync()).Should().BeFalse();

            (await first.PairAsync(HapSimulatorFixture.SetupCode)).Should().BeOfType<ConfigFlowResult.Finish>();
            (await simulator.IsPairedAsync()).Should().BeTrue();
            await first.WaitUntilAsync(() => first.Sink.CanonicalStateChanges.Count > 0, "The first state after pairing");

            (await first.PairAsync(HapSimulatorFixture.SetupCode)).Should().BeOfType<ConfigFlowResult.Error>();
        }

        shared.DeviceEventSink.Reset();
        await using var second = new HomeKitTestHost(shared);
        await second.StartAsync(simulator);
        await second.WaitUntilAsync(() => second.Sink.CanonicalStateChanges.Count > 0, "A state after the restart, without a setup code");
        var announced = second.Sink.Discovered.Select(device => device.SourceId).ToList();
        announced.Should().NotBeEmpty();

        (await second.RunActionAsync("unpair", new Dictionary<string, object?>())).Should().BeOfType<ConfigFlowResult.Finish>();

        (await simulator.IsPairedAsync()).Should().BeFalse();
        await second.WaitUntilAsync(() => announced.All(second.Sink.Removed.Contains), "The removal of every device");
        await second.WaitUntilAsync(
            () => second.Plugin.GetHealth().Status == PluginHealthStatus.NotConfigured, "The return to the unpaired state");
        shared.AuditWriter.AssertEntry("HomeKitAccessoryPaired");
        shared.AuditWriter.AssertEntry("HomeKitAccessoryUnpaired");
    }
}
