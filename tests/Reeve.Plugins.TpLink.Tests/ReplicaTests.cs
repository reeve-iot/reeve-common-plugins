using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.TpLink.Simulator;

namespace Reeve.Plugins.TpLink.Tests;

public sealed class ReplicaTests
{
    private static Rig Replica(SharedOwnership peers, SimulatedDevice device, Func<Timings, Timings>? time = null)
    {
        var membership = peers.ForReplica();
        var rig = new Rig([device], ownership: membership, ownsDevices: false, time: time);
        membership.Plugin = rig.Plugin;
        return rig;
    }

    private static async Task<(Rig Holder, Rig Follower)> PairAsync(SharedOwnership peers, SimulatedDevice device)
    {
        var holder = Replica(peers, device);
        await holder.StartAsync();
        await holder.HasStateAsync();
        var follower = Replica(peers, device);
        await follower.StartAsync();
        await Wait.Until(() => follower.Plugin.Workers.Count == 1 && follower.Plugin.GetHealth().Status == PluginHealthStatus.Healthy, "the follower knows the device", follower.Describe);
        return (holder, follower);
    }

    [Fact]
    public async Task Only_the_holder_talks_to_the_device_and_the_follower_publishes_nothing()
    {
        await using var device = Rig.Simulate("p100");
        var (holder, follower) = await PairAsync(new SharedOwnership(), device);
        await using var first = holder;
        await using var second = follower;

        await holder.NextStateAsync();
        await holder.NextStateAsync();

        device.Log.SignIns.Should().Be(1);
        follower.StatesOf().Should().BeEmpty();
        follower.Events.Discovered.Should().BeEmpty();
        follower.Events.AvailabilityChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task A_command_on_the_follower_runs_on_the_holder()
    {
        await using var device = Rig.Simulate("p100");
        var peers = new SharedOwnership();
        var (holder, follower) = await PairAsync(peers, device);
        await using var first = holder;
        await using var second = follower;

        await follower.SendAsync(Rig.Socket(1, true));

        device.Face.On.Should().BeTrue();
        peers.HolderCalls.Should().Be(1);
        holder.Last<OutletDevice>().Channels[0].IsOn.Should().BeTrue();
    }

    [Fact]
    public async Task The_follower_takes_over_when_the_holder_stops()
    {
        await using var device = Rig.Simulate("hs100");
        var (holder, follower) = await PairAsync(new SharedOwnership(), device);
        await using var second = follower;

        await holder.DisposeAsync();

        await follower.HasStateAsync();
        holder.Events.AvailabilityChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task A_lost_lease_ends_the_polling_without_an_offline_report()
    {
        await using var device = Rig.Simulate("p100");
        var peers = new SharedOwnership();
        await using var rig = Replica(peers, device, time => time with { Poll = TimeSpan.FromHours(1) });
        await rig.StartAsync();
        await rig.HasStateAsync();

        peers.TakeOverByAnotherHost(rig.SourceId);

        await Wait.Until(() => rig.Plugin.Workers.All(worker => !worker.Leads), "the replica steps down", rig.Describe);
        rig.Events.AvailabilityChanges.Should().BeEmpty();
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        rig.Plugin.TriggerResyncAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();
        rig.StatesOf().Should().ContainSingle();
    }

    [Fact]
    public async Task A_lease_that_signals_loss_but_is_still_held_does_not_make_the_loop_spin()
    {
        await using var device = Rig.Simulate("hs100");
        var peers = new SharedOwnership();
        var clock = new ParkingTime(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(90));
        var membership = peers.ForReplica();
        await using var rig = new Rig([device], ownership: membership, ownsDevices: false, clock: clock,
            time: time => time with { Poll = TimeSpan.FromSeconds(10), FollowerRetry = TimeSpan.FromMinutes(1) });
        membership.Plugin = rig.Plugin;
        await rig.StartAsync();
        await rig.HasStateAsync();

        peers.SignalLoss(rig.SourceId);

        await clock.WhenParkedAsync();
        rig.Plugin.Workers.Single().Leads.Should().BeFalse();
        rig.StatesOf().Should().ContainSingle();
    }
}
