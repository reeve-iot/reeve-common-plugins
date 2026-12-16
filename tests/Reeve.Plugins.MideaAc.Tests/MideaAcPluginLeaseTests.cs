using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.MideaAc.Device;
using Reeve.Plugins.MideaAc.Protocol;
using Reeve.Plugins.MideaAc.Tests.Protocol;

namespace Reeve.Plugins.MideaAc.Tests;

public class MideaAcPluginLeaseTests
{
    private const string TokenHex =
        "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff" +
        "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    private const string KeyHex = "0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0";

    private const string DeviceIp = "192.0.2.33";
    private const string DeviceIdText = "123456789012345";
    private const ulong DeviceId = 153_931_628_395_233;

    private const string StateReplyFrameHex = "aa22ac00000000000303c00146507f7f003000000065670000000000000000008bbc94";
    private const string CapabilitiesReplyFrameHex = "aa29ac00000000000303b5071202010113020101140201011502010116020101170201001a020101dedb";


    [Fact]
    public async Task A_follower_never_opens_a_connection()
    {
        var replica = await ReplicaBesidePeerHolderAsync();
        var factoryCalls = 0;

        await using var plugin = NewPlugin(replica, _ =>
        {
            Interlocked.Increment(ref factoryCalls);
            return new FakeMideaTransport();
        });

        await plugin.StartAsync(CancellationToken.None);
        await WaitForAsync(() => replica.AcquireAttempts >= 2 || Volatile.Read(ref factoryCalls) > 0);

        Volatile.Read(ref factoryCalls).Should().Be(0, "a follower must not touch the device");
        plugin.IsLeader.Should().BeFalse();

        await plugin.StopAsync(CancellationToken.None);
    }


    [Fact]
    public async Task A_follower_reports_healthy_with_a_note_rather_than_degraded()
    {
        var replica = await ReplicaBesidePeerHolderAsync();
        await using var plugin = NewPlugin(replica, _ => new FakeMideaTransport());

        await plugin.StartAsync(CancellationToken.None);
        await WaitForAsync(() => replica.AcquireAttempts >= 2 || plugin.IsLeader);

        var health = plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.Healthy);
        health.Message.Should().Contain("follower");

        await plugin.StopAsync(CancellationToken.None);
    }


    [Fact]
    public async Task Losing_the_lease_mid_run_tears_the_connection_down()
    {
        var lease = Substitute.For<IPluginConnectionLease>();
        lease.IsStillOwnedAsync(Arg.Any<CancellationToken>()).Returns(false);

        var transport = ScriptedDevice();
        await using var plugin = NewPlugin(OwnershipThatGrants(lease), _ => transport);

        await plugin.StartAsync(CancellationToken.None);
        await WaitForAsync(() => transport.IsDisposed
            && lease.ReceivedCalls().Any(call => call.GetMethodInfo().Name == nameof(IPluginConnectionLease.DisposeAsync)));

        transport.IsDisposed.Should().BeTrue();
        await lease.Received().DisposeAsync();

        await plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_lease_probe_that_throws_is_treated_as_a_loss_not_as_an_unknown()
    {
        var lease = Substitute.For<IPluginConnectionLease>();
        lease.IsStillOwnedAsync(Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new InvalidOperationException("database went away"));

        var transport = ScriptedDevice();
        await using var plugin = NewPlugin(OwnershipThatGrants(lease), _ => transport);

        await plugin.StartAsync(CancellationToken.None);
        await WaitForAsync(() => transport.IsDisposed);

        transport.IsDisposed.Should().BeTrue();

        await plugin.StopAsync(CancellationToken.None);
    }


    [Fact]
    public async Task Stopping_releases_the_lease_so_a_peer_can_take_over_at_once()
    {
        var shared = new SharedOwnership();
        var transport = ScriptedDevice();
        await using var plugin = NewPlugin(shared.ForReplica(), _ => transport);

        await plugin.StartAsync(CancellationToken.None);
        await WaitForAsync(() => plugin.IsLeader && plugin.LastState is not null);
        (await shared.ForReplica().TryAcquireAsync(DeviceIp)).Should().BeNull("the running leader holds the lease");

        await plugin.StopAsync(CancellationToken.None);

        (await shared.ForReplica().TryAcquireAsync(DeviceIp)).Should()
            .NotBeNull("the lease never expires on its own, so only the stopped leader's release lets the peer take it");
        transport.IsDisposed.Should().BeTrue();
    }


    [Fact]
    public async Task A_leader_connects_publishes_the_descriptor_and_publishes_state()
    {
        var lease = Substitute.For<IPluginConnectionLease>();
        lease.IsStillOwnedAsync(Arg.Any<CancellationToken>()).Returns(true);

        var events = Substitute.For<IDeviceEventSink>();
        var transport = ScriptedDevice();
        await using var plugin = NewPlugin(OwnershipThatGrants(lease), _ => transport, events);

        await plugin.StartAsync(CancellationToken.None);
        await WaitForAsync(() => plugin.LastState is not null);

        await events.Received().DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d is DiscoveredClimateDevice), Arg.Any<CancellationToken>());

        plugin.LastState!.TargetTemperature.Should().Be(22.0);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);

        await plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Capabilities_are_read_on_connect_rather_than_assumed()
    {
        var lease = Substitute.For<IPluginConnectionLease>();
        lease.IsStillOwnedAsync(Arg.Any<CancellationToken>()).Returns(true);

        var transport = ScriptedDevice();
        await using var plugin = NewPlugin(OwnershipThatGrants(lease), _ => transport);

        await plugin.StartAsync(CancellationToken.None);
        await WaitForAsync(() => plugin.Capabilities is not null);

        plugin.Capabilities!.SupportsEco.Should().BeTrue();
        plugin.Capabilities.SupportsEnergyStatistics.Should().BeFalse();

        await plugin.StopAsync(CancellationToken.None);
    }


    [Fact]
    public async Task Two_instances_on_a_shared_lock_table_produce_exactly_one_connection()
    {
        var shared = new SharedOwnership();
        var connections = new StrongBox<int>(0);

        IMideaTransport Counted(MideaAcConfig _)
        {
            Interlocked.Increment(ref connections.Value);
            return ScriptedDevice();
        }

        var firstReplica = shared.ForReplica();
        var secondReplica = shared.ForReplica();
        await using var first = NewPlugin(firstReplica, Counted);
        await using var second = NewPlugin(secondReplica, Counted);

        await first.StartAsync(CancellationToken.None);
        await second.StartAsync(CancellationToken.None);

        await WaitForAsync(() =>
            Volatile.Read(ref connections.Value) > 1 ||
            ((first.LastState is not null || second.LastState is not null) &&
             (firstReplica.AcquireAttempts >= 2 || secondReplica.AcquireAttempts >= 2)));

        Volatile.Read(ref connections.Value).Should().Be(1);
        (first.IsLeader ^ second.IsLeader).Should().BeTrue("exactly one replica may hold the device");

        await first.StopAsync(CancellationToken.None);
        await second.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_follower_takes_over_when_the_leader_stops()
    {
        var shared = new SharedOwnership();

        var secondReplica = shared.ForReplica();
        await using var first = NewPlugin(shared.ForReplica(), _ => ScriptedDevice());
        await using var second = NewPlugin(secondReplica, _ => ScriptedDevice());

        await first.StartAsync(CancellationToken.None);
        await WaitForAsync(() => first.IsLeader);

        await second.StartAsync(CancellationToken.None);
        await WaitForAsync(() => secondReplica.AcquireAttempts >= 2 || second.IsLeader);
        second.IsLeader.Should().BeFalse("the first instance already holds the device");

        await first.StopAsync(CancellationToken.None);

        await WaitForAsync(() => second.IsLeader);
        second.IsLeader.Should().BeTrue();

        await second.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_command_on_a_follower_runs_on_the_replica_that_holds_the_device()
    {
        var shared = new SharedOwnership();
        var followerConnections = 0;

        var leaderTransport = ScriptedDevice();
        var leaderReplica = shared.ForReplica();
        await using var leader = NewPlugin(leaderReplica, _ => leaderTransport);
        leaderReplica.Plugin = leader;

        var followerReplica = shared.ForReplica();
        await using var follower = NewPlugin(followerReplica, _ =>
        {
            Interlocked.Increment(ref followerConnections);
            return new FakeMideaTransport();
        });
        followerReplica.Plugin = follower;

        await leader.StartAsync(CancellationToken.None);
        await WaitForAsync(() => leader.IsLeader && leader.LastState is not null);
        await follower.StartAsync(CancellationToken.None);
        await WaitForAsync(() => followerReplica.AcquireAttempts >= 2 || Volatile.Read(ref followerConnections) > 0);

        var writesBefore = leaderTransport.Writes.Count;
        await follower.SendDeviceCommandAsync("x", SetTemperature(23), CancellationToken.None);

        leaderTransport.Writes.Count.Should().BeGreaterThan(writesBefore, "the holder ran the command against the device");
        shared.HolderCalls.Should().Be(1, "the holder runs a forwarded command itself instead of forwarding it again");
        Volatile.Read(ref followerConnections).Should().Be(0, "a follower never touches the device");

        await follower.StopAsync(CancellationToken.None);
        await leader.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_leader_runs_a_command_itself_without_asking_for_the_holder()
    {
        var shared = new SharedOwnership();
        var transport = ScriptedDevice();
        var replica = shared.ForReplica();
        await using var plugin = NewPlugin(replica, _ => transport);
        replica.Plugin = plugin;

        await plugin.StartAsync(CancellationToken.None);
        await WaitForAsync(() => plugin.IsLeader && plugin.LastState is not null);

        var writesBefore = transport.Writes.Count;
        await plugin.SendDeviceCommandAsync("x", SetTemperature(23), CancellationToken.None);

        transport.Writes.Count.Should().BeGreaterThan(writesBefore);
        shared.HolderCalls.Should().Be(0);

        await plugin.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(PluginHolderUnavailableReason.NoHolder)]
    [InlineData(PluginHolderUnavailableReason.NotTaken)]
    [InlineData(PluginHolderUnavailableReason.HolderMoved)]
    public async Task A_command_no_holder_ran_fails_as_not_executed_and_is_sent_once(PluginHolderUnavailableReason reason)
    {
        var shared = new SharedOwnership();
        var (follower, connections) = await FollowerBesidePeerHolderAsync(shared);
        await using var _ = follower;
        shared.CarrierFailure = new PluginHolderUnavailableException(DeviceIp, reason);

        var act = () => follower.SendDeviceCommandAsync("x", SetTemperature(20), CancellationToken.None);

        var thrown = await act.Should().ThrowExactlyAsync<InvalidOperationException>();
        thrown.WithMessage("*NOT executed*").WithInnerException<PluginHolderUnavailableException>();
        shared.HolderCalls.Should().Be(1);
        connections.Value.Should().Be(0);
    }

    [Fact]
    public async Task A_command_the_holder_may_have_run_times_out_and_is_not_sent_again()
    {
        var shared = new SharedOwnership();
        var (follower, connections) = await FollowerBesidePeerHolderAsync(shared);
        await using var _ = follower;
        shared.CarrierFailure = new PluginHolderCallUnconfirmedException(DeviceIp);

        var act = () => follower.SendDeviceCommandAsync("x", SetTemperature(20), CancellationToken.None);

        (await act.Should().ThrowExactlyAsync<TimeoutException>()).WithMessage("*may have been executed*");
        shared.HolderCalls.Should().Be(1, "a command that may have run is never sent again");
        connections.Value.Should().Be(0);
    }

    [Fact]
    public async Task A_command_cancelled_while_forwarded_is_cancelled_and_not_sent_again()
    {
        var shared = new SharedOwnership();
        var (follower, connections) = await FollowerBesidePeerHolderAsync(shared);
        await using var _ = follower;
        shared.CarrierFailure = new OperationCanceledException();

        var act = () => follower.SendDeviceCommandAsync("x", SetTemperature(20), CancellationToken.None);

        await act.Should().ThrowExactlyAsync<OperationCanceledException>();
        shared.HolderCalls.Should().Be(1);
        connections.Value.Should().Be(0);
    }

    [Fact]
    public async Task A_command_on_a_replica_that_is_not_the_leader_never_takes_the_lease()
    {
        var shared = new SharedOwnership();
        var replica = shared.ForReplica();
        await using var plugin = NewPlugin(replica, _ => new FakeMideaTransport());
        replica.Plugin = plugin;

        var act = () => plugin.SendDeviceCommandAsync("x", SetTemperature(20), CancellationToken.None);

        (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage("*NoHolder*NOT executed*");
        replica.AcquireAttempts.Should().Be(0, "only the worker loop takes the lease");
        (await shared.ForReplica().TryAcquireAsync(DeviceIp)).Should().NotBeNull("the lease is still free");
    }

    [Fact]
    public async Task Commands_racing_the_worker_for_a_free_lease_leave_the_worker_holding_it_and_polling()
    {
        var shared = new SharedOwnership();
        var replica = shared.ForReplica();
        await using var plugin = NewPlugin(replica, _ => ScriptedDevice());
        replica.Plugin = plugin;

        var commands = Enumerable.Range(0, 20)
            .Select(_ => Task.Run(async () =>
            {
                try
                {
                    await plugin.SendDeviceCommandAsync("x", SetTemperature(21), CancellationToken.None);
                }
                catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
                {
                }
            }))
            .ToList();
        await plugin.StartAsync(CancellationToken.None);
        await Task.WhenAll(commands);

        await WaitForAsync(() => plugin.IsLeader && plugin.LastState is not null);
        (await shared.ForReplica().TryAcquireAsync(DeviceIp)).Should().BeNull("the leader holds the lease");

        await plugin.StopAsync(CancellationToken.None);

        (await shared.ForReplica().TryAcquireAsync(DeviceIp)).Should().NotBeNull("stopping released the only lease taken");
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
        await using var plugin = follower;
        shared.HolderFailure = (Exception)Activator.CreateInstance(thrownOnHolder)!;

        var act = () => plugin.SendDeviceCommandAsync("x", SetTemperature(20), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<Exception>()).Which;
        thrown.GetType().Should().Be(expected);
        thrown.Message.Should().Match(message);
        thrown.InnerException.Should().BeOfType<PluginHolderCallFailedException>();
        shared.HolderCalls.Should().Be(1, "a command that failed on the holder is never sent again");
    }

    [Fact]
    public async Task A_command_on_a_follower_whose_holder_runs_no_instance_fails_as_not_executed()
    {
        var shared = new SharedOwnership();
        var (follower, _) = await FollowerBesidePeerHolderAsync(shared);
        await using var plugin = follower;

        var act = () => plugin.SendDeviceCommandAsync("x", SetTemperature(20), CancellationToken.None);

        (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage("*HolderMoved*NOT executed*");
    }

    private static async Task<SharedOwnership.Replica> ReplicaBesidePeerHolderAsync()
    {
        var shared = new SharedOwnership();
        (await shared.ForReplica().TryAcquireAsync(DeviceIp)).Should().NotBeNull();
        return shared.ForReplica();
    }

    private static async Task<(MideaAcPlugin Follower, StrongBox<int> Connections)> FollowerBesidePeerHolderAsync(
        SharedOwnership shared)
    {
        var peerLease = await shared.ForReplica().TryAcquireAsync(DeviceIp);
        peerLease.Should().NotBeNull();

        var connections = new StrongBox<int>(0);
        var replica = shared.ForReplica();
        var follower = NewPlugin(replica, _ =>
        {
            Interlocked.Increment(ref connections.Value);
            return new FakeMideaTransport();
        });
        replica.Plugin = follower;
        return (follower, connections);
    }

    private static Reeve.Contracts.Devices.Canonical.DeviceCommand SetTemperature(double celsius) =>
        Reeve.Contracts.Devices.Canonical.DeviceCommand.Single(
            Reeve.Contracts.Devices.Canonical.DeviceType.Climate,
            Reeve.Contracts.Devices.Canonical.DeviceCommandValue.Number("climate.targetTemperature", celsius));

    private static IPluginConnectionOwnership OwnershipThatGrants(IPluginConnectionLease lease)
    {
        var ownership = Substitute.For<IPluginConnectionOwnership>();
        ownership.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(lease);
        return ownership;
    }

    private static FakeMideaTransport ScriptedDevice()
    {
        var key = Convert.FromHexString(KeyHex);
        var plain = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        var session = FakeMideaDevice.SessionKeyFor(key, plain);

        var transport = new FakeMideaTransport { EndStreamWhenDrained = false };
        var handshakeDone = false;

        transport.OnWrite = _ =>
        {
            if (!handshakeDone)
            {
                handshakeDone = true;
                return [FakeMideaDevice.HandshakeReply(key, plain)];
            }

            var frameHex = transport.Writes.Count == 2 ? CapabilitiesReplyFrameHex : StateReplyFrameHex;
            return [FakeMideaDevice.Reply(session, DeviceId, Convert.FromHexString(frameHex))];
        };

        return transport;
    }

    private static MideaAcPlugin NewPlugin(
        IPluginConnectionOwnership ownership,
        Func<MideaAcConfig, IMideaTransport> transportFactory,
        IDeviceEventSink? events = null)
    {
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(events ?? Substitute.For<IDeviceEventSink>());
        host.TryGet<IPluginConnectionOwnership>().Returns(ownership);

        var config = new Dictionary<string, string>
        {
            ["DeviceIp"] = DeviceIp,
            ["DeviceId"] = DeviceIdText,
            ["Token"] = TokenHex,
            ["Key"] = KeyHex,
            ["PollIntervalSeconds"] = "30",
        };

        return new MideaAcPlugin(Guid.Parse("22222222-2222-2222-2222-222222222222"), config, host)
        {
            TransportFactory = transportFactory,
            HandshakeSettleDelay = TimeSpan.Zero,
            FollowerRetryInterval = TimeSpan.FromMilliseconds(20),
        };
    }

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 30_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("The expected condition did not occur within the timeout.");
    }
}
