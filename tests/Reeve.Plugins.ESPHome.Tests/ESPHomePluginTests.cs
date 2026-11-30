using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ESPHomePluginTests
{
    [Fact]
    public async Task Plugin_ShouldConnectAndDiscoverEntities()
    {
        await using var server = new MockESPHomeServer();
        server.Start();

        var hostServices = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(hostServices);
        hostServices.Logger.Returns(NullLogger.Instance);

        var config = new Dictionary<string, string>
        {
            { "MdnsEnabled", "false" }
        };

        var plugin = new ESPHomePlugin(Guid.NewGuid(), config, hostServices);
        var emitted = DeviceEventLog.AttachTo(hostServices);

        await plugin.StartAsync(default);

        await plugin.ConnectToDeviceAsync("00:11:22:33:44:55", "127.0.0.1", server.Port, null);

        await emitted.WaitForStateAsync("00:11:22:33:44:55/#switches");
        await emitted.WaitForStateAsync("00:11:22:33:44:55/temp1");
        await emitted.WaitForStateAsync("00:11:22:33:44:55/thermostat1");

        await hostServices.DeviceEvents.Received().DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d.SourceId == "00:11:22:33:44:55/#switches" && d.FriendlyName == "Mock ESPHome Device"),
            Arg.Any<CancellationToken>());

        await hostServices.DeviceEvents.Received().DeviceStateChangedAsync(
            "00:11:22:33:44:55/#switches",
            Arg.Is<CanonicalDevice>(d => IsSwitchChannelOn(d)),
            Arg.Is<string>(s => HasBool(s, "switch.channels[0].isOn", true)),
            Arg.Any<CancellationToken>());

        await hostServices.DeviceEvents.Received().DeviceStateChangedAsync(
            "00:11:22:33:44:55/temp1",
            Arg.Is<CanonicalDevice>(d => IsSensorTemperature(d, 21.5)),
            Arg.Is<string>(s => HasNumber(s, "temperature", 21.5)),
            Arg.Any<CancellationToken>());

        await hostServices.DeviceEvents.Received().DeviceStateChangedAsync(
            "00:11:22:33:44:55/thermostat1",
            Arg.Is<CanonicalDevice>(d => IsClimateSystemOff(d, 20.5, 22.0)),
            Arg.Is<string>(s => IsClimateObject(s)),
            Arg.Any<CancellationToken>());

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_state_is_published_with_the_time_it_was_received()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        var hostServices = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(hostServices);
        hostServices.Logger.Returns(NullLogger.Instance);
        var plugin = new ESPHomePlugin(Guid.NewGuid(), new Dictionary<string, string> { { "MdnsEnabled", "false" } }, hostServices);
        var emitted = DeviceEventLog.AttachTo(hostServices);
        await plugin.StartAsync(default);

        var before = DateTimeOffset.UtcNow;
        await plugin.ConnectToDeviceAsync("00:11:22:33:44:55", "127.0.0.1", server.Port, null);
        await emitted.WaitForStateAsync("00:11:22:33:44:55/temp1");
        var after = DateTimeOffset.UtcNow;

        var times = hostServices.DeviceEvents.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync) && call.GetArguments()[1] is CanonicalDevice)
            .Select(call => ((CanonicalDevice)call.GetArguments()[1]!).LastUpdateUtc)
            .ToArray();
        times.Should().NotBeEmpty().And.AllSatisfy(t => t.Should().NotBeNull().And.BeOnOrAfter(before).And.BeOnOrBefore(after));

        await plugin.StopAsync(default);
    }

    private static bool HasBool(string json, string key, bool expected)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == JsonValueKind.Object
            && doc.RootElement.TryGetProperty(key, out var v)
            && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            && v.GetBoolean() == expected;
    }

    private static bool HasNumber(string json, string key, double expected)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == JsonValueKind.Object
            && doc.RootElement.TryGetProperty(key, out var v)
            && v.ValueKind == JsonValueKind.Number
            && Math.Abs(v.GetDouble() - expected) < 0.0001;
    }

    private static bool IsClimateObject(string json) =>
        HasNumber(json, "current_temperature", 20.5)
        && HasNumber(json, "target_temperature", 22.0)
        && HasStringKey(json, "mode");

    private static bool HasStringKey(string json, string key)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == JsonValueKind.Object
            && doc.RootElement.TryGetProperty(key, out var v)
            && v.ValueKind == JsonValueKind.String
            && !string.IsNullOrEmpty(v.GetString());
    }

    private static bool IsSwitchChannelOn(CanonicalDevice device) =>
        device is SwitchDevice sw && sw.Channels.Count == 1 && sw.Channels[0].IsOn;

    private static bool IsSensorTemperature(CanonicalDevice device, double expected) =>
        device is SensorDevice sn && sn.Temperature == expected;

    private static bool IsClimateSystemOff(CanonicalDevice device, double currentTemp, double targetTemp) =>
        device is ClimateDevice cl
        && cl.Mode == ClimateModeTokens.SystemOff
        && cl.CurrentTemperature == currentTemp
        && cl.TargetTemperature == targetTemp;

    [Theory]
    [InlineData("dev1/thermostat1", "climate.mode", "{\"mode\":\"heat_cool\"}")]
    [InlineData("dev1/temp1", "light.isOn", "{\"state\":\"on\"}")]
    public async Task A_raw_command_to_an_entity_is_refused_rather_than_guessed(string deviceSourceId, string commandName, string payload)
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        var hostServices = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(hostServices);
        hostServices.Logger.Returns(NullLogger.Instance);
        var plugin = new ESPHomePlugin(Guid.NewGuid(), new Dictionary<string, string> { { "MdnsEnabled", "false" } }, hostServices);
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("dev1", "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        await plugin.Invoking(p => p.SendDeviceCommandAsync(deviceSourceId, commandName, payload, default))
            .Should().ThrowAsync<NotSupportedException>().WithMessage("*typed canonical commands only*");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task SendDeviceCommand_ShouldSendMessageToServer()
    {
        await using var server = new MockESPHomeServer();
        server.Start();

        var hostServices = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(hostServices);
        hostServices.Logger.Returns(NullLogger.Instance);

        var plugin = new ESPHomePlugin(Guid.NewGuid(), new Dictionary<string, string> { { "MdnsEnabled", "false" } }, hostServices);
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("dev1", "127.0.0.1", server.Port, null);

        await TestWaits.WaitForHandshakeAsync(server);

        await plugin.SendDeviceCommandAsync("dev1/#switches", "switch.channels[0].isOn", "{\"state\": true}", default);
        await TestWaits.WaitUntilAsync(
            () => server.ReceivedMessages.OfType<SwitchCommandRequest>().Any(),
            "the switch command to reach the device");

        server.ReceivedMessages.OfType<SwitchCommandRequest>()
            .Should().Contain(m => m.Key == 101 && m.State == true);

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task SendDeviceCommand_NoLiveConnection_NoOwnershipFacade_ShouldThrow()
    {
        var hostServices = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(hostServices);
        hostServices.Logger.Returns(NullLogger.Instance);
        hostServices.TryGet<Reeve.PluginAbstractions.Cluster.IPluginConnectionOwnership>()
            .Returns((Reeve.PluginAbstractions.Cluster.IPluginConnectionOwnership?)null);

        var plugin = new ESPHomePlugin(Guid.NewGuid(), new Dictionary<string, string> { { "MdnsEnabled", "false" } }, hostServices);
        await plugin.StartAsync(default);

        await plugin.Invoking(p => p.SendDeviceCommandAsync("missing-node/#switches", "switch.channels[0].isOn", "{\"state\": true}", default))
            .Should().ThrowAsync<InvalidOperationException>();

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task SendTypedDeviceCommand_NoLiveConnection_NoOwnershipFacade_ShouldThrow()
    {
        var hostServices = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(hostServices);
        hostServices.Logger.Returns(NullLogger.Instance);
        hostServices.TryGet<Reeve.PluginAbstractions.Cluster.IPluginConnectionOwnership>()
            .Returns((Reeve.PluginAbstractions.Cluster.IPluginConnectionOwnership?)null);

        var plugin = new ESPHomePlugin(Guid.NewGuid(), new Dictionary<string, string> { { "MdnsEnabled", "false" } }, hostServices);
        await plugin.StartAsync(default);

        var command = DeviceCommand.Single(DeviceType.Switch, DeviceCommandValue.Toggle("switch.isOn", true));
        await plugin.Invoking(p => p.SendDeviceCommandAsync("missing-node/#switches", command, default))
            .Should().ThrowAsync<InvalidOperationException>();

        await plugin.StopAsync(default);
    }
}
