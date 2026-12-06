using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Xunit;

namespace Reeve.Plugins.Cast.Tests;

public sealed class CastFollowerForwardingTests
{
    private const string Device = "cast-uuid";

    private static DeviceCommand Volume(int percent) =>
        DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.volume", percent));

    private static CastPlugin NewPlugin(SharedOwnership.Replica replica, IDeviceEventSink? events = null)
    {
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(events ?? Substitute.For<IDeviceEventSink>());
        host.TryGet<IPluginConnectionOwnership>().Returns(replica);
        var plugin = new CastPlugin(Guid.NewGuid(), new Dictionary<string, string> { ["MdnsEnabled"] = "false" }, host)
        {
            DeviceAuthenticator = CastTestPki.Default.Authenticator(),
            LeaseRetryInterval = TimeSpan.FromMilliseconds(50),
        };
        replica.Plugin = plugin;
        return plugin;
    }

    private static async Task<CastPlugin> HolderConnectedToAsync(SharedOwnership shared, MockCastReceiver receiver)
    {
        var events = Substitute.For<IDeviceEventSink>();
        var holder = NewPlugin(shared.ForReplica(), events);
        await holder.StartAsync(default);
        await holder.ConnectToDeviceAsync(Device, "127.0.0.1", receiver.Port, "Living Room TV");
        await WaitUntilAsync(() => events.ReceivedCalls().Any(c =>
            c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync)), "the holder to ingest state");
        shared.IsHeld(Device).Should().BeTrue("the holder took the device's lease");
        return holder;
    }

    private static async Task<(CastPlugin Follower, SharedOwnership.Replica Replica)> FollowerBesidePeerHolderAsync(
        SharedOwnership shared)
    {
        (await shared.ForReplica().TryAcquireAsync(Device)).Should().NotBeNull();
        var replica = shared.ForReplica();
        var follower = NewPlugin(replica);
        await follower.StartAsync(default);
        return (follower, replica);
    }

    [Fact]
    public async Task A_command_on_a_follower_runs_on_the_replica_that_holds_the_device()
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();
        var shared = new SharedOwnership();
        var holder = await HolderConnectedToAsync(shared, receiver);

        var follower = NewPlugin(shared.ForReplica());
        await follower.StartAsync(default);
        await follower.ConnectToDeviceAsync(Device, "127.0.0.1", receiver.Port, "Living Room TV");

        await follower.SendDeviceCommandAsync(Device, Volume(80), default);

        await WaitUntilAsync(() => receiver.LastSetVolumeLevel is { } l && Math.Abs(l - 0.8) < 1e-9,
            "the forwarded SET_VOLUME to reach the receiver");
        shared.HolderCalls.Should().Be(1, "the holder runs a forwarded command itself instead of forwarding it again");
        ((int)(await follower.CollectAsync(default))["discoveredDeviceCount"]!).Should().Be(0, "a follower never connects");

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
        await holder.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_command_on_the_holder_runs_there_without_asking_for_the_holder()
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();
        var shared = new SharedOwnership();
        var holder = await HolderConnectedToAsync(shared, receiver);

        await holder.SendDeviceCommandAsync(Device, Volume(40), default);

        await WaitUntilAsync(() => receiver.LastSetVolumeLevel is { } l && Math.Abs(l - 0.4) < 1e-9,
            "SET_VOLUME to reach the receiver");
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
        shared.CarrierFailure = new PluginHolderUnavailableException(Device, reason);

        var act = () => follower.SendDeviceCommandAsync(Device, Volume(20), default);

        (await act.Should().ThrowExactlyAsync<InvalidOperationException>())
            .WithMessage("*NOT executed*").WithInnerException<PluginHolderUnavailableException>();
        shared.HolderCalls.Should().Be(1);

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_command_the_holder_may_have_run_times_out_and_is_not_sent_again()
    {
        var shared = new SharedOwnership();
        var (follower, _) = await FollowerBesidePeerHolderAsync(shared);
        shared.CarrierFailure = new PluginHolderCallUnconfirmedException(Device);

        var act = () => follower.SendDeviceCommandAsync(Device, Volume(20), default);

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

        var act = () => follower.SendDeviceCommandAsync(Device, Volume(20), default);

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

        var act = () => follower.SendDeviceCommandAsync(Device, Volume(20), default);

        await act.Should().ThrowExactlyAsync<OperationCanceledException>();
        shared.HolderCalls.Should().Be(1);

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_command_on_a_replica_that_holds_no_lease_never_takes_or_releases_one()
    {
        var shared = new SharedOwnership();
        var (follower, replica) = await FollowerBesidePeerHolderAsync(shared);

        var forwarded = () => follower.SendDeviceCommandAsync(Device, Volume(20), default);
        (await forwarded.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage("*HolderMoved*NOT executed*");

        const string orphan = "free-device";
        var noHolder = () => follower.SendDeviceCommandAsync(orphan, Volume(20), default);
        (await noHolder.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage("*NoHolder*NOT executed*");

        replica.AcquireAttempts.Should().Be(0, "only the connection loop takes a lease");
        shared.IsHeld(Device).Should().BeTrue("the peer still holds its lease");
        shared.IsHeld(orphan).Should().BeFalse("the free lease is still free");

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_raw_command_on_a_follower_is_refused_without_reaching_the_holder()
    {
        var shared = new SharedOwnership();
        var (follower, _) = await FollowerBesidePeerHolderAsync(shared);

        var act = () => follower.SendDeviceCommandAsync(Device, "volume", "{}", default);

        (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage("*typed canonical command path*");
        shared.HolderCalls.Should().Be(0);

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        throw new TimeoutException($"Timed out waiting for {what}.");
    }
}
