using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.Onvif.Simulator;
using Xunit;

namespace Reeve.Plugins.Onvif.Tests;

public class HarnessTests
{
    [Fact]
    public async Task The_built_plugin_loads_in_the_sdk_harness_and_serves_a_simulated_camera()
    {
        var model = new CameraModel();
        await using var simulator = await OnvifSimulator.StartAsync(model);
        var host = new TestHost();
        await using var harness = new PluginHarness();
        var instanceId = Guid.NewGuid();

        var plugin = await harness.StartAsync(
            typeof(OnvifPlugin).Assembly.Location,
            new Dictionary<string, string>
            {
                [OnvifConfig.HostKey] = simulator.Address.Host,
                [OnvifConfig.PortKey] = simulator.Address.Port.ToString(),
                [OnvifConfig.UsernameKey] = model.Username!,
                [OnvifConfig.PasswordKey] = model.Password!,
            },
            host,
            instanceId);

        var camera = $"onvif-{instanceId}";
        await host.Signal.UntilAsync(
            () => host.Recorded.AvailabilityChanges.Any(a => a.DeviceSourceId == camera && a.Online), "the camera online");
        var input = plugin.Should().BeAssignableTo<IInputPlugin>().Subject;
        input.SupportsTypedCommands.Should().BeTrue();
        await input.SendDeviceCommandAsync(
            camera, DeviceCommand.Single(DeviceType.Camera, DeviceCommandValue.Number("camera.zoom", 75)), CancellationToken.None);

        simulator.Read(c => c.Zoom).Should().Be(0.75);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }
}
