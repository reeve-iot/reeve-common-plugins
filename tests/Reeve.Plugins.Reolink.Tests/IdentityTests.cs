using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Reolink.Simulator;
using Xunit;

namespace Reeve.Plugins.Reolink.Tests;

public class IdentityTests
{
    private const string OtherMac = "EC-71-DB-00-00-02";
    private const string Other = "ec71db000002";

    private static SimulatedDevice First(string kind) => kind == "nvr" ? SimulatedDevice.Nvr() : SimulatedDevice.Camera();

    private static SimulatedDevice Second(string kind) =>
        kind == "nvr" ? SimulatedDevice.Nvr(OtherMac) : SimulatedDevice.Camera(OtherMac);

    [Theory]
    [InlineData("camera", "camera")]
    [InlineData("camera", "nvr")]
    [InlineData("nvr", "camera")]
    public async Task Another_device_in_a_live_session_gets_no_command_and_is_reported(string first, string second)
    {
        await using var rig = await Rig.StartAsync(First(first), describeInterval: TimeSpan.FromMinutes(10));
        await rig.UntilOnlineAsync(Rig.Camera());
        var swappedIn = Second(second);

        rig.Simulator.Replace(swappedIn);

        await RefusesTwiceAsync(rig);
        await ReportsTheOtherDeviceAsync(rig, swappedIn);
    }

    [Theory]
    [InlineData("camera", "camera")]
    [InlineData("camera", "nvr")]
    [InlineData("nvr", "camera")]
    public async Task Another_device_is_noticed_when_the_session_is_renewed(string first, string second)
    {
        var clock = new ShiftedClock();
        await using var rig = await Rig.StartAsync(First(first), describeInterval: TimeSpan.FromDays(1), clock: clock);
        await rig.UntilOnlineAsync(Rig.Camera());
        var swappedIn = Second(second);

        rig.Simulator.Replace(swappedIn, acceptsTheOldSessions: true);
        clock.Advance(TimeSpan.FromMinutes(56));

        await RefusesTwiceAsync(rig);
        await ReportsTheOtherDeviceAsync(rig, swappedIn);
    }

    [Fact]
    public async Task Another_device_after_an_outage_is_refused_and_the_first_one_is_taken_back()
    {
        var first = SimulatedDevice.Camera();
        await using var rig = await Rig.StartAsync(first, describeInterval: TimeSpan.FromMinutes(10));
        await rig.UntilOnlineAsync(Rig.Camera());
        rig.Simulator.Unresponsive = true;
        await rig.UntilAsync(
            () => rig.Host.Recorded.AvailabilityChanges.Last(a => a.DeviceSourceId == Rig.Camera()) is { Online: false }, "offline");
        var swappedIn = SimulatedDevice.Camera(OtherMac);
        rig.Simulator.Replace(swappedIn);
        rig.Simulator.Unresponsive = false;

        await rig.UntilAsync(() => rig.Plugin.GetHealth().Message?.Contains("another device") is true, "the other device noticed");
        await RefusesTwiceAsync(rig);
        await ReportsTheOtherDeviceAsync(rig, swappedIn);

        rig.Simulator.Replace(first);
        await rig.UntilOnlineAsync(Rig.Camera());
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);
        (await rig.Plugin.GetPlaneIngestAsync(Rig.Camera())).Should().NotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_a_restart_or_a_takeover_another_device_gets_ids_of_its_own(bool takeover)
    {
        var host = new TestHost();
        if (takeover)
        {
            host.With<IPluginConnectionOwnership>(new FakeOwnership());
        }

        var device = SimulatedDevice.Camera(OtherMac);
        await using var rig = await Rig.StartAsync(device, host, describeInterval: TimeSpan.FromMinutes(10));
        await rig.UntilOnlineAsync(Rig.Camera(device: Other));

        rig.Host.Recorded.Discovered.Select(d => d.SourceId).Should().BeEquivalentTo(
            Rig.Camera(device: Other), Rig.Siren(device: Other));
        var send = () => rig.SendAsync(Rig.Siren(), DeviceType.Siren, DeviceCommandValue.Toggle("siren.isOn", true));
        (await send.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*nothing was sent*");
        device.Channels[0].SirenSounding.Should().BeFalse();
        (await rig.Plugin.GetPlaneIngestAsync(Rig.Camera())).Should().BeNull();
        (await rig.Plugin.GetPlaneIngestAsync(Rig.Camera(device: Other))).Should().NotBeNull();
        foreach (var old in new[] { Rig.Camera(), Rig.Siren() })
        {
            await rig.UntilAsync(
                () => rig.Host.Recorded.AvailabilityChanges.LastOrDefault(a => a.DeviceSourceId == old) is { Online: false }, $"{old} offline");
        }
    }

    [Fact]
    public async Task Another_device_that_takes_the_old_session_is_noticed_at_the_next_full_reading()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera());
        await rig.UntilOnlineAsync(Rig.Camera());
        var swappedIn = SimulatedDevice.Camera(OtherMac);

        rig.Simulator.Replace(swappedIn, acceptsTheOldSessions: true);

        await ReportsTheOtherDeviceAsync(rig, swappedIn);
    }

    [Fact]
    public async Task The_picture_of_another_device_stays_withheld_when_it_then_refuses_the_login()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera());
        await rig.UntilOnlineAsync(Rig.Camera());
        var swappedIn = SimulatedDevice.Camera(OtherMac);
        rig.Simulator.Replace(swappedIn);
        await ReportsTheOtherDeviceAsync(rig, swappedIn);

        rig.Simulator.RefusesLoginsWith = -5;
        await rig.UntilAsync(() => rig.Plugin.GetHealth().Message?.Contains("no free session") is true, "the refused login");

        (await rig.Plugin.GetPlaneIngestAsync(Rig.Camera())).Should().BeNull();
    }

    [Fact]
    public async Task A_replica_that_regains_the_lease_does_not_publish_another_device_under_the_old_ids()
    {
        var ownership = new FakeOwnership();
        await using var rig = await Rig.StartAsync(
            SimulatedDevice.Camera(), new TestHost().With<IPluginConnectionOwnership>(ownership));
        await rig.UntilOnlineAsync(Rig.Camera());
        ownership.Revoke();
        await rig.UntilFollowingAsync();
        var published = rig.Host.Recorded.CanonicalStateChanges.Count(change => change.DeviceSourceId == Rig.Camera());

        rig.Simulator.Replace(SimulatedDevice.Camera(OtherMac));
        ownership.Grant = true;

        await rig.UntilOnlineAsync(Rig.Camera(device: Other));
        rig.Host.Recorded.CanonicalStateChanges.Count(change => change.DeviceSourceId == Rig.Camera()).Should().Be(published);
    }

    [Theory]
    [InlineData("")]
    [InlineData("00:00:00:00:00:00")]
    public async Task A_device_without_a_mac_address_is_refused(string mac)
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(mac));

        await rig.UntilHealthAsync(PluginHealthStatus.Degraded);

        rig.Plugin.GetHealth().Message.Should().Contain("MAC address");
        rig.Host.Recorded.Discovered.Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_that_fails_to_name_itself_once_is_asked_again_without_a_new_login()
    {
        await using var rig = await Rig.StartAsync(
            SimulatedDevice.Camera(), prepare: simulator => simulator.FailingCommands["GetLocalLink"] = -12);
        await rig.UntilHealthAsync(PluginHealthStatus.Degraded);
        rig.Plugin.GetHealth().Message.Should().Contain("GetLocalLink");

        rig.Simulator.FailingCommands.Clear();

        await rig.UntilOnlineAsync(Rig.Camera());
        rig.Simulator.LoginCount.Should().Be(1);
    }

    private static async Task RefusesTwiceAsync(Rig rig)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var send = () => rig.SendAsync(
                Rig.Camera(), DeviceType.Camera, DeviceCommandValue.Enum("camera.nightVisionIllumination", "off"));
            await send.Should().ThrowAsync<InvalidOperationException>();
        }
    }

    private static async Task ReportsTheOtherDeviceAsync(Rig rig, SimulatedDevice swappedIn)
    {
        await rig.UntilAsync(() => rig.Plugin.GetHealth().Message?.Contains("another device") is true, "the other device noticed");
        var health = rig.Plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.Degraded);
        health.Message.Should().Contain(Other).And.Contain("Correct the address");
        await rig.UntilAsync(
            () => rig.Host.Recorded.AvailabilityChanges.GroupBy(change => change.DeviceSourceId).All(group => !group.Last().Online),
            "every device of the first one offline");
        rig.Host.Recorded.Discovered.Should().OnlyContain(device => !device.SourceId.Contains(Other));
        swappedIn.Channels.Should().OnlyContain(channel => channel.InfraredState == "Auto");
        (await rig.Plugin.GetPlaneIngestAsync(Rig.Camera())).Should().BeNull();
    }
}
