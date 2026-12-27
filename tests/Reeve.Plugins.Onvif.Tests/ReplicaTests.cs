using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Xunit;

namespace Reeve.Plugins.Onvif.Tests;

public class ReplicaTests
{
    private static TestHost Host(FakeOwnership ownership) => new TestHost().With<IPluginConnectionOwnership>(ownership);

    [Fact]
    public async Task A_replica_without_the_lease_publishes_nothing_and_still_gives_the_picture()
    {
        var ownership = new FakeOwnership { Grant = false };
        await using var rig = await Rig.StartAsync(host: Host(ownership));
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy, OnvifPlugin.FollowerNote);

        (await rig.Plugin.GetPlaneIngestAsync(Rig.Camera))!.Address!.AbsolutePath.Should().Be("/live/prof_main");
        (await rig.Plugin.GetMediaOriginAsync(Rig.Camera)).Should().NotBeNull();
        await rig.SendAsync(Rig.Camera, DeviceCommandValue.Number("camera.zoom", 10));
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);

        ownership.Forwarded.Should().ContainSingle().Which.DeviceSourceId.Should().Be(Rig.Camera);
        ownership.Resyncs.Should().ContainSingle();
        rig.Host.Recorded.Discovered.Should().BeEmpty();
        rig.Host.Recorded.AvailabilityChanges.Should().BeEmpty();
        rig.Simulator.CreatedSubscriptions.Should().Be(0);
        rig.Simulator.Count("AbsoluteMove").Should().Be(0);
    }

    [Fact]
    public async Task Losing_the_lease_releases_the_subscription_and_is_no_outage()
    {
        var ownership = new FakeOwnership();
        await using var rig = await Rig.StartAsync(c => c.States["motion"] = Say.Motion(true), host: Host(ownership));
        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is true, "motion");
        await rig.UntilOnlineAsync(Rig.Relay);

        ownership.Revoke();

        await rig.UntilHealthAsync(PluginHealthStatus.Healthy, OnvifPlugin.FollowerNote);
        ownership.Released.Should().Be(1);
        rig.Simulator.LiveSubscriptions.Should().Be(0);
        rig.Host.Recorded.AvailabilityChanges.Should().OnlyContain(a => a.Online);
        rig.States<CameraDevice>(Rig.Camera)[^1].Motion.Should().BeTrue();
    }

    [Fact]
    public async Task A_replica_that_takes_over_learns_the_state_before_it_publishes()
    {
        var ownership = new FakeOwnership { Grant = false };
        await using var rig = await Rig.StartAsync(c => c.States["motion"] = Say.Motion(true), host: Host(ownership));
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy, OnvifPlugin.FollowerNote);

        ownership.Grant = true;

        await rig.UntilOnlineAsync();
        rig.States<CameraDevice>(Rig.Camera)[0].Motion.Should().BeTrue();
    }
}
