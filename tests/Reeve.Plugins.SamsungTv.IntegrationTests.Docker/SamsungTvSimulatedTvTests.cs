using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.SamsungTv.Scenarios;
using Xunit;

namespace Reeve.Plugins.SamsungTv.IntegrationTests;

[Collection(SamsungTvSimulatorCollection.Name)]
public sealed class SamsungTvPairingFlowTests(SamsungTvSimulatorFixture tv) : SamsungTvPairingScenarios(tv);

[Collection(SamsungTvSimulatorCollection.Name)]
public sealed class SamsungTvPowerTests(SamsungTvSimulatorFixture tv) : SamsungTvPowerScenarios(tv);

[Collection(SamsungTvSimulatorCollection.Name)]
public sealed class SamsungTvIdentityTests(SamsungTvSimulatorFixture tv) : SamsungTvIdentityScenarios(tv);

[Collection(SamsungTvSimulatorCollection.Name)]
public sealed class SamsungTvReplicaTests(SamsungTvSimulatorFixture tv) : SamsungTvReplicaScenarios(tv);

[Collection(SamsungTvSimulatorCollection.Name)]
public sealed class SamsungTvPluginTests(SamsungTvSimulatorFixture tv) : SamsungTvPluginScenarios(tv)
{
    private readonly SamsungTvSimulatorFixture tv = tv;

    [Fact]
    public async Task The_built_assembly_starts_through_the_SDK_harness_and_reports_the_TV()
    {
        await tv.StartTestAsync();
        var config = await SamsungTvTestHost.PairAsync(tv);
        using var host = SamsungTvTestHost.Host();
        await using var harness = new PluginHarness();

        var plugin = await harness.StartAsync(typeof(SamsungTvPluginFactory).Assembly.Location, config, host);
        await ((IInputPlugin)plugin).TriggerResyncAsync(CancellationToken.None);

        host.DeviceEventSink.Discovered.Should().ContainSingle().Which.SourceId.Should().Be("uuid:6a1c2f0e-5b1d-4c3a-9d2e-0123456789ab");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }
}
