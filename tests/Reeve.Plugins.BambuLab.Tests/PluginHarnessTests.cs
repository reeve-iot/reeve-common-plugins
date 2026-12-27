using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.BambuLab.Tests;

public sealed class PluginHarnessTests
{
    private static string PluginDll()
    {
        var testOutput = new DirectoryInfo(AppContext.BaseDirectory);
        var configuration = testOutput.Parent!.Name;
        var root = testOutput.Parent.Parent!.Parent!.Parent!.Parent!.FullName;
        return Path.Combine(
            root, "src", "Reeve.Plugins.BambuLab", "bin", configuration, testOutput.Name, "Reeve.Plugins.BambuLab.dll");
    }

    [Fact]
    public async Task The_packed_assembly_loads_through_its_factory_and_reports_a_printer()
    {
        await using var printer = Fixture.Printer("x1c");
        await using var harness = new PluginHarness();
        using var host = new FakePluginHostServices();

        var plugin = await harness.StartAsync(PluginDll(), Fixture.Settings(printer), host);

        var input = plugin.Should().BeAssignableTo<IInputPlugin>().Subject;
        input.SupportsTypedCommands.Should().BeTrue();
        await Wait.Until(() => plugin.GetHealth().Status == PluginHealthStatus.Healthy, "the plugin is Healthy");
        host.DeviceEventSink.Discovered.Should().HaveCount(7);
        host.DeviceEventSink.Latest<ApplianceDevice>("bambu:00M00A000000000")!
            .OperationalState.Should().Be(ApplianceOperationalStateTokens.Running);
    }

    [Fact]
    public async Task The_factory_describes_a_configuration_the_plugin_reads()
    {
        await using var harness = new PluginHarness();

        var factory = harness.LoadFactory(PluginDll());

        factory.PluginTypeId.Should().Be("bambu-lab");
        factory.Category.Should().Be(PluginCategory.Input);
        factory.ConfigurationSchema.Where(f => f.Required).Select(f => f.Name)
            .Should().BeEquivalentTo("Host", "Serial", "AccessCode");
        factory.ConfigurationSchema.Single(f => f.Name == "AccessCode").Sensitive.Should().BeTrue();
    }
}
