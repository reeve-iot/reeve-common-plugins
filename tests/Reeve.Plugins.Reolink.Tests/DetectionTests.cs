using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.Reolink.Simulator;
using Xunit;

namespace Reeve.Plugins.Reolink.Tests;

public class DetectionTests
{
    [Fact]
    public async Task Motion_is_reported_as_a_heartbeat_and_as_state_while_it_lasts()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera());
        await rig.UntilOnlineAsync(Rig.Camera());

        rig.Simulator.Change(device => device.Channels[0].Motion = true);

        await rig.UntilAsync(
            () => rig.Events(Rig.Camera(), DeviceEventTypeTokens.CameraMotionDetected).Count >= 3, "three motion heartbeats");
        await rig.UntilAsync(() => rig.State<CameraDevice>(Rig.Camera()).Motion is true, "motion state on");

        rig.Simulator.Change(device => device.Channels[0].Motion = false);

        await rig.UntilAsync(() => rig.State<CameraDevice>(Rig.Camera()).Motion is false, "motion state off");
        var beats = rig.Events(Rig.Camera(), DeviceEventTypeTokens.CameraMotionDetected).Count;
        await rig.AfterPollsAsync(3);
        rig.Events(Rig.Camera(), DeviceEventTypeTokens.CameraMotionDetected).Should().HaveCount(beats);
    }

    [Theory]
    [InlineData("people", "person")]
    [InlineData("vehicle", "vehicle")]
    [InlineData("dog_cat", "animal")]
    public async Task A_detection_is_reported_once_when_it_starts(string vendorClass, string objectClass)
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera());
        await rig.UntilOnlineAsync(Rig.Camera());
        await rig.AfterPollsAsync(1);

        rig.Simulator.Change(device => device.Channels[0].ActiveAi.Add(vendorClass));

        await rig.UntilAsync(
            () => rig.Events(Rig.Camera(), DeviceEventTypeTokens.CameraObjectDetected).Count == 1, "one detection");
        await rig.AfterPollsAsync(3);
        rig.Events(Rig.Camera(), DeviceEventTypeTokens.CameraObjectDetected)
            .Should().ContainSingle().Which.Payload.ObjectClass.Should().Be(objectClass);
    }

    [Fact]
    public async Task A_detection_that_ends_and_starts_again_is_reported_again()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera());
        await rig.UntilOnlineAsync(Rig.Camera());
        await rig.AfterPollsAsync(1);

        rig.Simulator.Change(device => device.Channels[0].ActiveAi.Add("people"));
        await rig.UntilAsync(
            () => rig.Events(Rig.Camera(), DeviceEventTypeTokens.CameraObjectDetected).Count == 1, "the first detection");
        rig.Simulator.Change(device => device.Channels[0].ActiveAi.Clear());
        await rig.AfterPollsAsync(2);
        rig.Simulator.Change(device => device.Channels[0].ActiveAi.Add("people"));

        await rig.UntilAsync(
            () => rig.Events(Rig.Camera(), DeviceEventTypeTokens.CameraObjectDetected).Count == 2, "the second detection");
    }

    [Fact]
    public async Task A_detection_already_going_on_at_start_is_not_reported()
    {
        var device = SimulatedDevice.Camera();
        device.Channels[0].ActiveAi.Add("people");
        await using var rig = await Rig.StartAsync(device);
        await rig.UntilOnlineAsync(Rig.Camera());

        await rig.AfterPollsAsync(3);

        rig.Events(Rig.Camera(), DeviceEventTypeTokens.CameraObjectDetected).Should().BeEmpty();
    }

    [Fact]
    public async Task A_press_of_the_doorbell_is_reported_once()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Doorbell());
        await rig.UntilOnlineAsync(Rig.Camera());
        await rig.AfterPollsAsync(1);

        rig.Simulator.Change(device => device.Channels[0].VisitorPressed = true);

        await rig.UntilAsync(
            () => rig.Events(Rig.Camera(), DeviceEventTypeTokens.CameraDoorbellPressed).Count == 1, "the press");
        await rig.AfterPollsAsync(3);
        rig.Events(Rig.Camera(), DeviceEventTypeTokens.CameraDoorbellPressed).Should().ContainSingle();
    }

    [Fact]
    public async Task A_package_at_the_doorbell_is_reported()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Doorbell());
        await rig.UntilOnlineAsync(Rig.Camera());
        await rig.AfterPollsAsync(1);

        rig.Simulator.Change(device => device.Channels[0].ActiveAi.Add("package"));

        await rig.UntilAsync(
            () => rig.Events(Rig.Camera(), DeviceEventTypeTokens.CameraObjectDetected).Any(e => e.Payload.ObjectClass == "package"),
            "the package");
    }

    [Fact]
    public async Task A_channel_without_the_events_command_still_reports_motion_and_detections()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Nvr());
        await rig.UntilOnlineAsync(Rig.Camera(1));
        await rig.AfterPollsAsync(1, "GetMdState");

        rig.Simulator.Change(device =>
        {
            device.Channels[1].Motion = true;
            device.Channels[1].ActiveAi.Add("vehicle");
        });

        await rig.UntilAsync(
            () => rig.Events(Rig.Camera(1), DeviceEventTypeTokens.CameraMotionDetected).Count >= 1, "motion on channel 1");
        await rig.UntilAsync(
            () => rig.Events(Rig.Camera(1), DeviceEventTypeTokens.CameraObjectDetected).Any(e => e.Payload.ObjectClass == "vehicle"),
            "the vehicle on channel 1");
        rig.Events(Rig.Camera(0), DeviceEventTypeTokens.CameraMotionDetected).Should().BeEmpty();
    }

    [Fact]
    public async Task Events_carry_the_time_they_were_read()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera());
        await rig.UntilOnlineAsync(Rig.Camera());
        await rig.AfterPollsAsync(1);

        rig.Simulator.Change(device => device.Channels[0].ActiveAi.Add("people"));

        await rig.UntilAsync(() => rig.Host.Recorded.DeviceEvents.Count > 0, "an event");
        var recorded = rig.Host.Recorded.DeviceEvents.First();
        recorded.ObservedAtUtc.Should().Be(recorded.Event.OccurredAtUtc);
    }
}
