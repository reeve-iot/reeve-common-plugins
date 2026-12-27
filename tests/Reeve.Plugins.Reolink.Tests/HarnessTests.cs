using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.Reolink.Simulator;
using Xunit;

namespace Reeve.Plugins.Reolink.Tests;

public class HarnessTests
{
    [Fact]
    public async Task The_built_plugin_loads_in_the_sdk_harness_and_serves_a_simulated_recorder()
    {
        var device = SimulatedDevice.Nvr();
        await using var simulator = await ReolinkSimulator.StartAsync(device);
        var host = new TestHost();
        await using var harness = new PluginHarness();
        var instanceId = Guid.NewGuid();

        var plugin = await harness.StartAsync(
            typeof(ReolinkPlugin).Assembly.Location,
            new Dictionary<string, string>
            {
                [ReolinkConfig.HostKey] = simulator.BaseAddress.Host,
                [ReolinkConfig.PortKey] = simulator.BaseAddress.Port.ToString(),
                [ReolinkConfig.UsernameKey] = device.Username,
                [ReolinkConfig.PasswordKey] = device.Password,
            },
            host,
            instanceId);

        var garden = $"reolink-{instanceId}-ec71db000001-ch0";
        await host.Signal.UntilAsync(
            () => host.Recorded.AvailabilityChanges.Any(a => a.DeviceSourceId == garden && a.Online), "the first channel online");
        var input = plugin.Should().BeAssignableTo<IInputPlugin>().Subject;
        input.SupportsTypedCommands.Should().BeTrue();
        await input.SendDeviceCommandAsync(
            garden,
            DeviceCommand.Single(DeviceType.Camera, DeviceCommandValue.Enum("camera.nightVision", "on")),
            CancellationToken.None);

        simulator.Read(d => d.Channels[0].DayNight).Should().Be("Black&White");
        await host.Signal.UntilAsync(() => plugin.GetHealth().Status == PluginHealthStatus.Healthy, "a healthy plugin");
    }
}
