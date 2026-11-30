using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ESPHomeFollowerForwardingTests
{
    private const string Node = "n";
    private const string Device = "n/#switches";

    private static readonly MockSwitch A = new(201, "a", "Alpha", InitiallyOn: false);
    private static readonly MockSwitch B = new(202, "b", "Bravo", InitiallyOn: false);

    private static DeviceCommand TurnOnChannel0() =>
        DeviceCommand.Single(DeviceType.Switch, DeviceCommandValue.Toggle("switch.channels[0].isOn", true));

    private static IEnumerable<SwitchCommandRequest> Sent(MockESPHomeServer server) =>
        server.ReceivedMessages.OfType<SwitchCommandRequest>();

    private static (ESPHomePlugin Plugin, IPluginHostServices Host) NewPlugin(SharedOwnership.Replica replica)
    {
        var host = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(host);
        host.Logger.Returns(NullLogger.Instance);
        host.TryGet<IPluginConnectionOwnership>().Returns(replica);
        var plugin = new ESPHomePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["MdnsEnabled"] = "false" }, host)
        {
            LeaseRetryInterval = TimeSpan.FromMilliseconds(50),
        };
        replica.Plugin = plugin;
        return (plugin, host);
    }

    private static async Task<ESPHomePlugin> HolderConnectedToAsync(SharedOwnership shared, MockESPHomeServer server)
    {
        var (holder, host) = NewPlugin(shared.ForReplica());
        var log = DeviceEventLog.AttachTo(host);
        await holder.StartAsync(default);
        await holder.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);
        await log.WaitForDiscoveryAsync(d => d.SourceId == Device, "the switch device on the holder");
        shared.IsHeld(Node).Should().BeTrue("the holder took the node's lease");
        return holder;
    }

    private static async Task<(ESPHomePlugin Follower, SharedOwnership.Replica Replica)> FollowerBesidePeerHolderAsync(
        SharedOwnership shared)
    {
        (await shared.ForReplica().TryAcquireAsync(Node)).Should().NotBeNull();
        var replica = shared.ForReplica();
        var (follower, _) = NewPlugin(replica);
        await follower.StartAsync(default);
        return (follower, replica);
    }

    [Fact]
    public async Task A_typed_command_on_a_follower_runs_on_the_replica_that_holds_the_node()
    {
        await using var server = new MockESPHomeServer { Switches = [A, B] };
        server.Start();
        var shared = new SharedOwnership();
        var holder = await HolderConnectedToAsync(shared, server);

        var followerReplica = shared.ForReplica();
        var (follower, _) = NewPlugin(followerReplica);
        await follower.StartAsync(default);
        await follower.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);

        await follower.SendDeviceCommandAsync(Device, TurnOnChannel0(), default);

        await TestWaits.WaitUntilAsync(() => Sent(server).Any(), "the forwarded command to reach the node");
        Sent(server).Should().ContainSingle().Which.Key.Should().Be(A.Key);
        shared.HolderCalls.Should().Be(1, "the holder runs a forwarded command itself instead of forwarding it again");
        ((int)(await follower.CollectAsync(default))["discoveredNodeCount"]!).Should().Be(0, "a follower never connects");

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
        await holder.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_raw_command_on_a_follower_runs_on_the_replica_that_holds_the_node()
    {
        await using var server = new MockESPHomeServer { Switches = [A, B] };
        server.Start();
        var shared = new SharedOwnership();
        var holder = await HolderConnectedToAsync(shared, server);
        var (follower, _) = NewPlugin(shared.ForReplica());
        await follower.StartAsync(default);

        await follower.SendDeviceCommandAsync(Device, "switch.channels[1].isOn", "{\"state\": true}", default);

        await TestWaits.WaitUntilAsync(() => Sent(server).Any(), "the forwarded raw command to reach the node");
        Sent(server).Should().ContainSingle().Which.Key.Should().Be(B.Key);
        shared.HolderCalls.Should().Be(1);

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
        await holder.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_command_on_the_holder_runs_there_without_asking_for_the_holder()
    {
        await using var server = new MockESPHomeServer { Switches = [A, B] };
        server.Start();
        var shared = new SharedOwnership();
        var holder = await HolderConnectedToAsync(shared, server);

        await holder.SendDeviceCommandAsync(Device, TurnOnChannel0(), default);

        await TestWaits.WaitUntilAsync(() => Sent(server).Any(), "the command to reach the node");
        shared.HolderCalls.Should().Be(0);

        await holder.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Theory]
    [InlineData(PluginHolderUnavailableReason.NoHolder)]
    [InlineData(PluginHolderUnavailableReason.NotTaken)]
    [InlineData(PluginHolderUnavailableReason.HolderMoved)]
    public async Task A_command_no_holder_ran_fails_as_not_executed_and_is_sent_once(PluginHolderUnavailableReason reason)
    {
        var shared = new SharedOwnership();
        var (follower, _) = await FollowerBesidePeerHolderAsync(shared);
        shared.CarrierFailure = new PluginHolderUnavailableException(Node, reason);

        var typed = () => follower.SendDeviceCommandAsync(Device, TurnOnChannel0(), default);
        var raw = () => follower.SendDeviceCommandAsync(Device, "switch.channels[0].isOn", "{\"state\": true}", default);

        (await typed.Should().ThrowExactlyAsync<InvalidOperationException>())
            .WithMessage("*NOT executed*").WithInnerException<PluginHolderUnavailableException>();
        (await raw.Should().ThrowExactlyAsync<InvalidOperationException>())
            .WithMessage("*NOT executed*").WithInnerException<PluginHolderUnavailableException>();
        shared.HolderCalls.Should().Be(2);

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_command_the_holder_may_have_run_times_out_and_is_not_sent_again()
    {
        var shared = new SharedOwnership();
        var (follower, _) = await FollowerBesidePeerHolderAsync(shared);
        shared.CarrierFailure = new PluginHolderCallUnconfirmedException(Node);

        var act = () => follower.SendDeviceCommandAsync(Device, TurnOnChannel0(), default);

        (await act.Should().ThrowExactlyAsync<TimeoutException>()).WithMessage("*may have been executed*");
        shared.HolderCalls.Should().Be(1, "a command that may have run is never sent again");

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Theory]
    [InlineData(typeof(TimeoutException), typeof(TimeoutException), "*(timeout)*may have been executed*")]
    [InlineData(typeof(ArgumentException), typeof(InvalidOperationException), "*(invalid-argument)*its log has the reason*")]
    [InlineData(typeof(NotSupportedException), typeof(InvalidOperationException), "*(not-supported)*its log has the reason*")]
    [InlineData(typeof(InvalidOperationException), typeof(InvalidOperationException), "*(error)*its log has the reason*")]
    public async Task A_command_that_failed_on_the_holder_times_out_only_when_it_timed_out_there(
        Type thrownOnHolder, Type expected, string message)
    {
        var shared = new SharedOwnership();
        var (follower, _) = await FollowerBesidePeerHolderAsync(shared);
        shared.HolderFailure = (Exception)Activator.CreateInstance(thrownOnHolder)!;

        var act = () => follower.SendDeviceCommandAsync(Device, TurnOnChannel0(), default);

        var thrown = (await act.Should().ThrowAsync<Exception>()).Which;
        thrown.GetType().Should().Be(expected);
        thrown.Message.Should().Match(message);
        thrown.InnerException.Should().BeOfType<PluginHolderCallFailedException>();
        shared.HolderCalls.Should().Be(1, "a command that failed on the holder is never sent again");

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_command_cancelled_while_forwarded_is_cancelled_and_not_sent_again()
    {
        var shared = new SharedOwnership();
        var (follower, _) = await FollowerBesidePeerHolderAsync(shared);
        shared.CarrierFailure = new OperationCanceledException();

        var act = () => follower.SendDeviceCommandAsync(Device, TurnOnChannel0(), default);

        await act.Should().ThrowExactlyAsync<OperationCanceledException>();
        shared.HolderCalls.Should().Be(1);

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_command_on_a_replica_that_holds_no_lease_never_takes_or_releases_one()
    {
        var shared = new SharedOwnership();
        var (follower, replica) = await FollowerBesidePeerHolderAsync(shared);

        var forwarded = () => follower.SendDeviceCommandAsync(Device, TurnOnChannel0(), default);
        (await forwarded.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage("*HolderMoved*NOT executed*");

        var orphan = "free-node";
        var noHolder = () => follower.SendDeviceCommandAsync($"{orphan}/#switches", TurnOnChannel0(), default);
        (await noHolder.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage("*NoHolder*NOT executed*");

        replica.AcquireAttempts.Should().Be(0, "only the connection loop takes a lease");
        shared.IsHeld(Node).Should().BeTrue("the peer still holds its lease");
        shared.IsHeld(orphan).Should().BeFalse("the free lease is still free");

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }
}
