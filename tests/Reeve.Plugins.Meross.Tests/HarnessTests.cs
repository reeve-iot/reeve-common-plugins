using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.Meross.Tests;

public sealed class HarnessTests
{
    [Fact]
    public async Task The_packaged_assembly_loads_through_its_factory_and_controls_a_plug()
    {
        using var device = new MerossSimulator("mss310r");
        using var host = new FakePluginHostServices().With<IHttpEgress>(device);
        await using var harness = new PluginHarness();

        var plugin = await harness.StartAsync(
            typeof(MerossPluginFactory).Assembly.Location,
            new Dictionary<string, string> { ["Host"] = "192.0.2.20", ["Key"] = MerossSimulator.Key },
            host);
        var input = plugin.Should().BeAssignableTo<IInputPlugin>().Subject;

        await Until(() => host.DeviceEventSink.CanonicalStateChanges.Count > 0);
        input.SupportsTypedCommands.Should().BeTrue();
        host.DeviceEventSink.Discovered.Should().ContainSingle().Which.Should().BeOfType<DiscoveredOutletDevice>();

        await input.SendDeviceCommandAsync(
            Rig.Root,
            DeviceCommand.Single(DeviceType.Outlet, DeviceCommandValue.Toggle("outlet.channels[1].isOn", false)),
            CancellationToken.None);

        ((OutletDevice)host.DeviceEventSink.CanonicalStateChanges.Last().State).Channels.Single().IsOn.Should().BeFalse();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for the first state.");
            }

            await Task.Delay(5);
        }
    }
}
