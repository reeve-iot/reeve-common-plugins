using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ESPHomeLifecycleAndUnknownFilterTests
{
    private static IPluginHostServices NewHost()
    {
        var hostServices = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(hostServices);
        hostServices.Logger.Returns(NullLogger.Instance);
        return hostServices;
    }

    private static IPluginHostServices NewHost(ILogger logger)
    {
        var hostServices = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(hostServices);
        hostServices.Logger.Returns(logger);
        return hostServices;
    }

    [Fact]
    public async Task StopAsync_WithMdnsDiscoveryRunning_DoesNotThrow()
    {
        var scanning = new LogSignal("mDNS discovery");
        var plugin = new ESPHomePlugin(Guid.NewGuid(), new Dictionary<string, string> { { "MdnsEnabled", "true" } }, NewHost(scanning));

        await plugin.StartAsync(default);
        await TestWaits.WaitForSignalAsync(scanning.Reached, "the mDNS discovery loop to enter a scan");

        await plugin.Invoking(p => p.StopAsync(default)).Should().NotThrowAsync();
    }

    [Fact]
    public async Task DisposeAsync_WithMdnsDiscoveryRunning_DoesNotThrow()
    {
        var scanning = new LogSignal("mDNS discovery");
        var plugin = new ESPHomePlugin(Guid.NewGuid(), new Dictionary<string, string> { { "MdnsEnabled", "true" } }, NewHost(scanning));

        await plugin.StartAsync(default);
        await TestWaits.WaitForSignalAsync(scanning.Reached, "the mDNS discovery loop to enter a scan");

        await plugin.Invoking(p => p.DisposeAsync().AsTask()).Should().NotThrowAsync();
    }

    [Fact]
    public async Task Discovery_ByDefault_DoesNotExportUnknownDevices()
    {
        await using var server = new MockESPHomeServer(includeUnknownEntity: true);
        server.Start();
        var host = NewHost();

        var plugin = new ESPHomePlugin(Guid.NewGuid(), new Dictionary<string, string> { { "MdnsEnabled", "false" } }, host);
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("node1", "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        await host.DeviceEvents.Received().DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d.SourceId == "node1/#switches" && d is DiscoveredSwitchDevice),
            Arg.Any<CancellationToken>());

        await host.DeviceEvents.DidNotReceive().DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d is DiscoveredUnknownDevice),
            Arg.Any<CancellationToken>());

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task Discovery_WhenExportUnknownEnabled_ExportsUnknownDevices()
    {
        await using var server = new MockESPHomeServer(includeUnknownEntity: true);
        server.Start();
        var host = NewHost();

        var plugin = new ESPHomePlugin(
            Guid.NewGuid(),
            new Dictionary<string, string> { { "MdnsEnabled", "false" }, { "ExportUnknownDevices", "true" } },
            host);
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("node1", "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        await host.DeviceEvents.Received().DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d is DiscoveredUnknownDevice && d.SourceId == "node1/reset_button"),
            Arg.Any<CancellationToken>());

        await plugin.StopAsync(default);
    }

    [Fact]
    public void Factory_ExposesExportUnknownDevicesConfigField_DefaultingOff()
    {
        var factory = new EspHomePluginFactory();

        var field = factory.ConfigurationSchema.SingleOrDefault(f => f.Name == "ExportUnknownDevices");

        field.Should().NotBeNull("operators need a toggle to opt into importing unmapped devices");
        field!.Type.Should().Be(PluginConfigFieldType.Boolean);
        field.DefaultValue.Should().Be("false");
        field.Required.Should().BeFalse();
    }
}
