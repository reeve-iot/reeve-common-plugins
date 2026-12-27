using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.Broadlink.Simulator;

namespace Reeve.Plugins.Broadlink.Tests;

public sealed class HarnessTests
{
    private static string PluginDll()
    {
        var testOutput = new DirectoryInfo(AppContext.BaseDirectory);
        var configuration = testOutput.Parent!.Name;
        var framework = testOutput.Name;
        return Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Reeve.Plugins.Broadlink", "bin", configuration,
            framework, "Reeve.Plugins.Broadlink.dll"));
    }

    [Fact]
    public async Task The_built_plugin_loads_through_its_factory_and_serves_a_plug()
    {
        await using var simulated = Rig.Simulate("sp4b");
        await using var harness = new PluginHarness();
        using var host = new FakePluginHostServices();

        var plugin = await harness.StartAsync(PluginDll(), Rig.ConfigFor(simulated), host);
        await Wait.Until(() => host.DeviceEventSink.CanonicalStateChanges.Count > 0, "the plug is published");

        host.DeviceEventSink.Discovered.Should().ContainSingle().Which.Should().BeOfType<DiscoveredOutletDevice>();
        var input = plugin.Should().BeAssignableTo<IInputPlugin>().Subject;
        input.SupportsTypedCommands.Should().BeTrue();

        await input.SendDeviceCommandAsync(
            "broadlink-34ea34000006",
            DeviceCommand.Single(DeviceType.Outlet, DeviceCommandValue.Toggle("outlet.channels[1].isOn", true)),
            CancellationToken.None);

        ((JsonPlugBehaviour)simulated.Behaviour).Written.Should().Equal("""{"pwr":1}""");
        await Wait.Until(() => plugin.GetHealth().Status == PluginHealthStatus.Healthy, "the plugin is healthy");
    }

    [Fact]
    public async Task The_built_plugin_serves_a_remote_and_offers_its_actions()
    {
        await using var simulated = Rig.Simulate("rm4pro");
        await using var harness = new PluginHarness();
        using var host = new FakePluginHostServices();

        var plugin = await harness.StartAsync(PluginDll(), Rig.ConfigFor(simulated), host);
        await Wait.Until(() => host.DeviceEventSink.CanonicalStateChanges.Count > 0, "the remote is published");

        var flows = plugin.Should().BeAssignableTo<Reeve.PluginAbstractions.Actions.IInstanceActionFlowProvider>().Subject;
        flows.InstanceActionFlows.Select(f => f.ActionId).Should().BeEquivalentTo("learn-code", "delete-code");

        await ((IInputPlugin)plugin).SendDeviceCommandAsync(
            "broadlink-34ea34000010", "broadlink.send_code", """{"broadlink.send_code":"JgAMAAABKJMTEhM3EwANBQ=="}""",
            CancellationToken.None);

        ((RemoteBehaviour)simulated.Behaviour).Transmitted.Should().ContainSingle();
    }
}
