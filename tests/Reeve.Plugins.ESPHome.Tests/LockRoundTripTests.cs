using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class LockRoundTripTests
{
    private const string Node = "00:11:22:33:44:55";

    private static ListEntitiesLockResponse FrontDoor() => new() { Key = 201, ObjectId = "front_door", Name = "Front door" };

    [Fact]
    public async Task A_listed_lock_is_imported_with_its_state_and_takes_a_lock_command()
    {
        await using var server = new MockESPHomeServer { Lock = FrontDoor() };
        server.Start();
        var hostServices = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(hostServices);
        hostServices.Logger.Returns(NullLogger.Instance);
        var plugin = new ESPHomePlugin(Guid.NewGuid(), new Dictionary<string, string> { { "MdnsEnabled", "false" } }, hostServices);
        var emitted = DeviceEventLog.AttachTo(hostServices);
        await plugin.StartAsync(default);

        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await emitted.WaitForStateAsync($"{Node}/front_door");

        emitted.Discovered.Should().Contain(d => d is DiscoveredLockDevice && d.SourceId == $"{Node}/front_door");
        emitted.States.Where(s => s.SourceId == $"{Node}/front_door").Select(s => s.Device)
            .Should().ContainSingle().Which.Should().BeOfType<LockDevice>().Which.LockState.Should().Be(LockStateTokens.Locked);

        await plugin.SendDeviceCommandAsync($"{Node}/front_door",
            DeviceCommand.Single(DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Unlocked)), default);
        await TestWaits.WaitUntilAsync(() => server.ReceivedMessages.OfType<LockCommandRequest>().Any(),
            "the lock command to reach the node as a LockCommandRequest frame");

        server.ReceivedMessages.OfType<LockCommandRequest>().Should().ContainSingle()
            .Which.Should().Match<LockCommandRequest>(m => m.Key == 201 && m.Command == LockCommand.LockUnlock);

        await plugin.StopAsync(default);
    }

    [Fact]
    public void A_lock_command_without_a_lock_state_is_refused_rather_than_sent_as_unlock()
    {
        var act = () => EspHomeCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.Lock, DeviceCommandValue.Number("lock.batteryLevel", 50)), FrontDoor());

        act.Should().Throw<InvalidOperationException>().WithMessage("*carries no lock state*");
    }
}
