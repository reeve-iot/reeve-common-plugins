using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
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

    [Theory]
    [InlineData("GetEvents", 0)]
    [InlineData("GetAiState", 1)]
    [InlineData("GetMdState", 1)]
    public async Task A_poll_the_device_fails_does_not_report_a_lasting_detection_again(string command, int channel)
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Nvr(), describeInterval: TimeSpan.FromMinutes(10));
        await rig.UntilOnlineAsync(Rig.Camera(channel));
        rig.Simulator.Change(device => device.Channels[channel].ActiveAi.Add("people"));
        await rig.UntilAsync(
            () => rig.Events(Rig.Camera(channel), DeviceEventTypeTokens.CameraObjectDetected).Count == 1, "the detection");

        rig.Simulator.FailingCommands[command] = -17;
        await rig.UntilAsync(() => rig.State<CameraDevice>(Rig.Camera(channel)).Motion is null, "motion unknown");
        rig.Simulator.FailingCommands.Clear();
        await rig.UntilAsync(() => rig.State<CameraDevice>(Rig.Camera(channel)).Motion is false, "motion known again");
        await rig.AfterPollsAsync(3, command);

        rig.Events(Rig.Camera(channel), DeviceEventTypeTokens.CameraObjectDetected).Should().ContainSingle();
    }

    [Fact]
    public async Task A_press_that_starts_while_a_poll_fails_is_reported_by_the_next_one()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Doorbell(), describeInterval: TimeSpan.FromMinutes(10));
        await rig.UntilOnlineAsync(Rig.Camera());
        await rig.AfterPollsAsync(1);
        rig.Simulator.FailingCommands["GetEvents"] = -12;
        await rig.UntilAsync(() => rig.State<CameraDevice>(Rig.Camera()).Motion is null, "motion unknown");

        rig.Simulator.Change(device => device.Channels[0].VisitorPressed = true);
        rig.Simulator.FailingCommands.Clear();

        await rig.UntilAsync(
            () => rig.Events(Rig.Camera(), DeviceEventTypeTokens.CameraDoorbellPressed).Count == 1, "the press");
    }

    [Fact]
    public async Task A_doorbell_whose_events_fail_during_the_full_reading_keeps_reporting_presses()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Doorbell(), describeInterval: TimeSpan.FromMinutes(10));
        await rig.UntilOnlineAsync(Rig.Camera());
        rig.Simulator.FailingCommands["GetEvents"] = -12;
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await rig.UntilHealthAsync(PluginHealthStatus.Degraded);
        rig.Simulator.FailingCommands.Clear();
        await rig.UntilAsync(() => rig.State<CameraDevice>(Rig.Camera()).Motion is false, "motion known again");

        rig.Simulator.Change(device => device.Channels[0].VisitorPressed = true);

        await rig.UntilAsync(
            () => rig.Events(Rig.Camera(), DeviceEventTypeTokens.CameraDoorbellPressed).Count == 1, "the press");
    }

    [Fact]
    public async Task A_doorbell_that_reconnects_with_a_failing_reading_keeps_its_presses_and_capabilities()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Doorbell(), describeInterval: TimeSpan.FromMinutes(10));
        await rig.UntilOnlineAsync(Rig.Camera());
        rig.Simulator.Change(device => device.Channels[0].Online = false);
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await rig.UntilAsync(
            () => rig.Host.Recorded.AvailabilityChanges.Last(a => a.DeviceSourceId == Rig.Camera()) is { Online: false }, "offline");
        rig.Simulator.FailingCommands["GetEvents"] = -17;
        rig.Simulator.FailingCommands["GetIsp"] = -17;
        rig.Simulator.Change(device => device.Channels[0].Online = true);
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await rig.UntilHealthAsync(PluginHealthStatus.Degraded);
        rig.Simulator.FailingCommands.Clear();
        await rig.UntilAsync(() => rig.State<CameraDevice>(Rig.Camera()).Motion is false, "motion known again");

        rig.Simulator.Change(device => device.Channels[0].VisitorPressed = true);

        await rig.UntilAsync(
            () => rig.Events(Rig.Camera(), DeviceEventTypeTokens.CameraDoorbellPressed).Count == 1, "the press");
        rig.Host.Recorded.Discovered.OfType<DiscoveredCameraDevice>().Should()
            .OnlyContain(camera => camera.Motion != null && camera.NightVision != null);
    }

    [Fact]
    public async Task A_declared_doorbell_reports_a_press_while_a_setting_it_never_had_starts_to_fail()
    {
        var device = new SimulatedDevice
        {
            Name = "Front door", Model = "Doorbell", Type = "IPC",
            Channels = [new SimulatedChannel { Index = 0, Name = "Front door", Model = "Doorbell", IsDoorbell = true }],
        };
        await using var rig = await Rig.StartAsync(device, describeInterval: TimeSpan.FromMinutes(10));
        await rig.UntilOnlineAsync(Rig.Camera());
        var readings = 0;
        rig.Simulator.FailingCommands["GetAiState"] = -12;
        rig.Simulator.CommandReceived += received =>
        {
            if (received.Command == "GetAiState")
            {
                readings++;
                device.Channels[0].VisitorPressed = readings == 1;
            }
        };

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);

        await rig.UntilAsync(() => Volatile.Read(ref readings) >= 4, "four readings with a press during the first two");
        rig.Events(Rig.Camera(), DeviceEventTypeTokens.CameraDoorbellPressed).Should().ContainSingle();
    }

    [Fact]
    public async Task Older_firmware_that_reports_detections_as_plain_numbers_is_understood()
    {
        var device = new SimulatedDevice
        {
            Name = "Old", Model = "RLC-510A", Type = "IPC",
            Channels =
            [
                new SimulatedChannel
                {
                    Index = 0, Name = "Old", Model = "RLC-510A", AnswersGetEvents = false, ReportsAiAsNumbers = true,
                    AiClasses = ["people", "vehicle"],
                },
            ],
        };
        await using var rig = await Rig.StartAsync(device);
        await rig.UntilOnlineAsync(Rig.Camera());
        await rig.AfterPollsAsync(1, "GetAiState");

        rig.Simulator.Change(d => d.Channels[0].ActiveAi.Add("people"));

        await rig.UntilAsync(
            () => rig.Events(Rig.Camera(), DeviceEventTypeTokens.CameraObjectDetected).Any(e => e.Payload.ObjectClass == "person"),
            "the person");
    }

    [Fact]
    public async Task A_battery_camera_reports_motion_from_its_infrared_sensor()
    {
        var device = new SimulatedDevice
        {
            Name = "Hub", Model = "Reolink Home Hub", Type = "HOMEHUB",
            Channels = [new SimulatedChannel { Index = 0, Name = "Gate", Model = "Argus", HasBattery = true }],
        };
        await using var rig = await Rig.StartAsync(device);
        await rig.UntilOnlineAsync(Rig.Camera());
        rig.State<CameraDevice>(Rig.Camera()).Motion.Should().BeFalse();

        rig.Simulator.Change(d => d.Channels[0].Motion = true);

        await rig.UntilAsync(() => rig.State<CameraDevice>(Rig.Camera()).Motion is true, "motion state on");
        rig.Events(Rig.Camera(), DeviceEventTypeTokens.CameraMotionDetected).Should().NotBeEmpty();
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
