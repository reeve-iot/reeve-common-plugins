using System.Text.Json.Nodes;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.Plugins.UniFiProtect.Simulator;

namespace Reeve.Plugins.UniFiProtect.Tests;

public sealed class ConsoleEndToEndTests
{
    [Fact]
    public async Task Every_camera_light_and_sensor_of_the_console_is_declared_and_the_chime_is_not()
    {
        await using var running = await RunningPlugin.StartAsync();

        running.Host.DeviceEventSink.Discovered.Select(device => device.SourceId).Should().BeEquivalentTo(
        [
            $"camera-{World.Driveway}", $"camera-{World.Doorbell}", $"camera-{World.Shed}",
            $"light-{World.Floodlight}", $"sensor-{World.BackDoor}", $"sensor-{World.LaundryLeak}",
        ]);
        running.Plugin.GetHealth().Should().Match<PluginHealthReport>(health =>
            health.Status == PluginHealthStatus.Healthy
            && health.Message!.Contains("UniFi Protect 7.4.119")
            && health.Message.Contains("3 camera(s), 1 light(s), 2 sensor(s)"));
    }

    [Fact]
    public async Task A_camera_declares_only_what_its_feature_flags_advertise()
    {
        await using var running = await DirectPlugin.StartConnectedAsync();
        var discovered = running.Host.DeviceEventSink.Discovered.OfType<DiscoveredCameraDevice>().ToList();

        var driveway = discovered.Single(camera => camera.SourceId == $"camera-{World.Driveway}");
        driveway.FriendlyName.Should().Be("Driveway");
        driveway.Motion.Should().NotBeNull();
        driveway.HdrMode!.IsControllable.Should().BeTrue();
        driveway.MicrophoneVolume.Should().Match<DiscoveredNumericFeature>(volume =>
            volume.IsControllable && volume.MinValue == 1 && volume.MaxValue == 100);
        driveway.StatusLight!.IsControllable.Should().BeTrue();
        driveway.AvailableEventTypes.Should().BeEquivalentTo(
            [DeviceEventTypeTokens.CameraObjectDetected, DeviceEventTypeTokens.CameraSoundDetected]);

        var doorbell = discovered.Single(camera => camera.SourceId == $"camera-{World.Doorbell}");
        doorbell.AvailableEventTypes.Should().BeEquivalentTo(
            [DeviceEventTypeTokens.CameraObjectDetected, DeviceEventTypeTokens.CameraDoorbellPressed]);

        var shed = discovered.Single(camera => camera.SourceId == $"camera-{World.Shed}");
        (shed.HdrMode, shed.MicrophoneVolume, shed.MicrophoneMuted, shed.StatusLight).Should().Be((null, null, null, null));
        shed.AvailableEventTypes.Should().BeEmpty();
    }

    [Fact]
    public async Task The_first_state_of_each_device_carries_the_console_values()
    {
        await using var running = await DirectPlugin.StartConnectedAsync();

        running.Host.Latest<CameraDevice>($"camera-{World.Driveway}").Should().Match<CameraDevice>(camera =>
            camera.Online && camera.Motion == false && camera.HdrMode == true && camera.MicrophoneMuted == false
            && camera.MicrophoneVolume == 80 && camera.StatusLight == true);
        running.Host.Latest<CameraDevice>($"camera-{World.Shed}").Should().Match<CameraDevice>(camera =>
            !camera.Online && camera.HdrMode == null && camera.MicrophoneVolume == null && camera.StatusLight == null);
        running.Host.Latest<LightDevice>($"light-{World.Floodlight}").Should().Match<LightDevice>(light =>
            light.Online && !light.IsOn && light.Brightness == 50);
        running.Host.Latest<SensorDevice>($"sensor-{World.BackDoor}").Should().Match<SensorDevice>(sensor =>
            sensor.Temperature == 21.5 && sensor.Humidity == 48 && sensor.Illuminance == 120
            && sensor.ContactOpen == false && sensor.MotionDetected == false && sensor.TamperDetected == false
            && sensor.LeakDetected == null && sensor.BatteryLevel == 88 && sensor.BatteryLow == false);
        running.Host.Latest<SensorDevice>($"sensor-{World.LaundryLeak}").Should().Match<SensorDevice>(sensor =>
            sensor.LeakDetected == false && sensor.Temperature == null && sensor.ContactOpen == null
            && sensor.MotionDetected == null && sensor.BatteryLevel == 12 && sensor.BatteryLow == true);
        running.Host.DeviceEventSink.AvailabilityChanges.Should().Contain(change =>
            change.DeviceSourceId == $"camera-{World.Shed}" && !change.Online);
    }

    [Fact]
    public async Task A_sensor_declares_what_its_mount_and_settings_make_it_measure()
    {
        await using var running = await DirectPlugin.StartConnectedAsync();
        var sensors = running.Host.DeviceEventSink.Discovered.OfType<DiscoveredSensorDevice>().ToList();

        var door = sensors.Single(sensor => sensor.SourceId == $"sensor-{World.BackDoor}");
        new object?[] { door.Temperature, door.Humidity, door.Illuminance, door.MotionDetected, door.ContactOpen,
            door.TamperDetected, door.BatteryLevel, door.BatteryLow }.Should().NotContainNulls();
        door.LeakDetected.Should().BeNull();

        var leak = sensors.Single(sensor => sensor.SourceId == $"sensor-{World.LaundryLeak}");
        leak.LeakDetected.Should().NotBeNull();
        new object?[] { leak.Temperature, leak.Humidity, leak.Illuminance, leak.MotionDetected, leak.ContactOpen }
            .Should().OnlyContain(feature => feature == null);
    }

    [Fact]
    public async Task A_pushed_sensor_change_reaches_the_device_state()
    {
        await using var running = await DirectPlugin.StartConnectedAsync();

        await running.Simulator.UpdateDeviceAsync("sensors", World.BackDoor, new JsonObject
        {
            ["isOpened"] = true,
            ["stats"] = new JsonObject { ["temperature"] = new JsonObject { ["value"] = 19.25 } },
        });

        var state = await running.Host.EventuallyState<SensorDevice>(
            $"sensor-{World.BackDoor}", sensor => sensor.ContactOpen == true, "the door to read open");
        state.Temperature.Should().Be(19.25);
        state.Humidity.Should().Be(48, "a partial update leaves the readings it does not name");
    }

    [Fact]
    public async Task A_leak_and_a_tamper_are_reported_while_the_console_holds_their_timestamps()
    {
        await using var running = await DirectPlugin.StartConnectedAsync();

        await running.Simulator.UpdateDeviceAsync("sensors", World.LaundryLeak, new JsonObject { ["leakDetectedAt"] = 1766800000000 });
        await running.Host.EventuallyState<SensorDevice>(
            $"sensor-{World.LaundryLeak}", sensor => sensor.LeakDetected == true, "the leak to be reported");

        await running.Simulator.UpdateDeviceAsync("sensors", World.LaundryLeak, new JsonObject { ["leakDetectedAt"] = null });
        await running.Host.EventuallyState<SensorDevice>(
            $"sensor-{World.LaundryLeak}", sensor => sensor.LeakDetected == false, "the leak to clear");

        await running.Simulator.UpdateDeviceAsync("sensors", World.BackDoor, new JsonObject { ["tamperingDetectedAt"] = 1766800000000 });
        await running.Host.EventuallyState<SensorDevice>(
            $"sensor-{World.BackDoor}", sensor => sensor.TamperDetected == true, "the tamper to be reported");
    }

    [Fact]
    public async Task A_remounted_sensor_is_declared_again_with_its_new_capabilities()
    {
        await using var running = await DirectPlugin.StartConnectedAsync();

        await running.Simulator.UpdateDeviceAsync("sensors", World.BackDoor, new JsonObject
        {
            ["mountType"] = "leak",
            ["leakSettings"] = new JsonObject { ["isInternalEnabled"] = true },
        });

        var declared = await Awaiting.Eventually(
            () => running.Host.DeviceEventSink.Discovered.OfType<DiscoveredSensorDevice>()
                .LastOrDefault(sensor => sensor.SourceId == $"sensor-{World.BackDoor}" && sensor.LeakDetected is not null),
            "the sensor to be declared as a leak sensor");
        declared.ContactOpen.Should().BeNull();
        declared.Temperature.Should().BeNull();
    }

    [Fact]
    public async Task A_camera_going_offline_is_reported_as_unavailable()
    {
        await using var running = await DirectPlugin.StartConnectedAsync();

        await running.Simulator.UpdateDeviceAsync("cameras", World.Driveway, new JsonObject { ["state"] = "DISCONNECTED" });

        await running.Host.EventuallyState<CameraDevice>(
            $"camera-{World.Driveway}", camera => !camera.Online, "the camera to read offline");
        await Awaiting.Eventually(
            () => running.Host.DeviceEventSink.AvailabilityChanges.Any(change =>
                change.DeviceSourceId == $"camera-{World.Driveway}" && !change.Online),
            "the camera to be reported unavailable");
    }

    [Fact]
    public async Task An_offline_camera_gets_no_state_report_because_the_host_would_read_it_as_online()
    {
        await using var running = await DirectPlugin.StartConnectedAsync();
        var source = $"camera-{World.Driveway}";
        await running.Simulator.UpdateDeviceAsync("cameras", World.Driveway, new JsonObject { ["state"] = "DISCONNECTED" });
        await running.Host.EventuallyUnavailable(source);
        running.Host.DeviceEventSink.Reset();

        await running.Simulator.UpdateDeviceAsync("cameras", World.Driveway, new JsonObject { ["micVolume"] = 41, ["name"] = "Gate" });
        await running.Simulator.UpdateDeviceAsync("lights", World.Floodlight, new JsonObject { ["isLightOn"] = true });
        await running.Host.EventuallyState<LightDevice>($"light-{World.Floodlight}", light => light.IsOn, "a later update");
        await running.Plugin.TriggerResyncAsync(CancellationToken.None);

        running.Host.DeviceEventSink.Discovered.Should().NotContain(device => device.SourceId == source);
        running.Host.DeviceEventSink.CanonicalStateChanges.Should().NotContain(change => change.DeviceSourceId == source);

        await running.Simulator.UpdateDeviceAsync("cameras", World.Driveway, new JsonObject { ["state"] = "CONNECTED" });
        await running.Host.EventuallyState<CameraDevice>(
            source, camera => camera.Online && camera.MicrophoneVolume == 41 && camera.FriendlyName == "Gate", "the camera to come back with what changed");
        await Awaiting.Eventually(
            () => running.Host.DeviceEventSink.AvailabilityChanges.LastOrDefault(change => change.DeviceSourceId == source)?.Online is true,
            "the camera to be reported available");
    }

    [Fact]
    public async Task A_ring_and_a_detection_are_reported_even_while_the_camera_reads_offline()
    {
        await using var running = await DirectPlugin.StartConnectedAsync();
        var source = $"camera-{World.Doorbell}";
        await running.Simulator.UpdateDeviceAsync("cameras", World.Doorbell, new JsonObject { ["state"] = "DISCONNECTED" });
        await running.Host.EventuallyUnavailable(source);

        await running.Simulator.StartEventAsync("motion", World.Doorbell);
        await running.Simulator.StartEventAsync("ring", World.Doorbell);
        await running.Simulator.StartEventAsync("smartDetectZone", World.Doorbell, "person");

        await Awaiting.Eventually(
            () => running.Host.DeviceEventSink.DeviceEvents.Any(occurred =>
                occurred.Event.EventType == DeviceEventTypeTokens.CameraObjectDetected),
            "the detection");
        running.Host.DeviceEventSink.DeviceEvents.Select(occurred => (occurred.DeviceSourceId, occurred.Event.EventType))
            .Should().Equal((source, DeviceEventTypeTokens.CameraDoorbellPressed), (source, DeviceEventTypeTokens.CameraObjectDetected));
    }

    [Fact]
    public async Task A_camera_that_disconnects_in_motion_ends_its_motion()
    {
        await using var running = await DirectPlugin.StartConnectedAsync();
        var source = $"camera-{World.Driveway}";
        await running.Simulator.StartEventAsync("motion", World.Driveway);
        await running.Host.EventuallyState<CameraDevice>(source, camera => camera.Motion == true, "motion to start");

        await running.Simulator.UpdateDeviceAsync("cameras", World.Driveway, new JsonObject { ["state"] = "DISCONNECTED" });

        await running.Host.EventuallyUnavailable(source);
        running.Host.Latest<CameraDevice>(source)!.Motion.Should().BeFalse();
    }

    [Fact]
    public async Task Motion_is_on_and_repeated_while_the_console_keeps_the_motion_event_open()
    {
        await using var direct = await DirectPlugin.StartConnectedAsync();
        var source = $"camera-{World.Driveway}";

        var motion = await direct.Simulator.StartEventAsync("motion", World.Driveway);
        await Awaiting.Eventually(() => Heartbeats(direct, source) == 1, "motion to start");
        direct.Host.Latest<CameraDevice>(source)!.Motion.Should().BeTrue();
        direct.Clock.Advance(CameraMotionReporting.RepeatEvery);
        await Awaiting.Eventually(() => Heartbeats(direct, source) == 2, "the motion heartbeat to repeat");

        await direct.Simulator.EndEventAsync(motion);
        await direct.Host.EventuallyState<CameraDevice>(source, camera => camera.Motion == false, "motion to end");
        direct.Clock.Advance(CameraMotionReporting.RepeatEvery);
        await direct.Plugin.TriggerResyncAsync(CancellationToken.None);
        Heartbeats(direct, source).Should().Be(2, "nothing is repeated once the event has ended");
    }

    private static int Heartbeats(DirectPlugin direct, string source)
        => direct.Host.DeviceEventSink.DeviceEvents.Count(occurred =>
            occurred.DeviceSourceId == source && occurred.Event.EventType == DeviceEventTypeTokens.CameraMotionDetected);

    [Fact]
    public async Task A_resync_keeps_a_motion_that_is_going_on_and_announces_no_ring_twice()
    {
        await using var running = await DirectPlugin.StartConnectedAsync();
        var ring = await running.Simulator.StartEventAsync("ring", World.Doorbell);
        await running.Simulator.StartEventAsync("motion", World.Doorbell);
        await running.Host.EventuallyState<CameraDevice>(
            $"camera-{World.Doorbell}", camera => camera.Motion == true, "motion to start");

        await ((IInputPlugin)running.Plugin).TriggerResyncAsync(CancellationToken.None);
        await running.Simulator.EndEventAsync(ring);
        await running.Simulator.UpdateDeviceAsync("cameras", World.Doorbell, new JsonObject { ["name"] = "Porch" });
        await running.Simulator.StartEventAsync("smartDetectZone", World.Doorbell, "person");
        await Awaiting.Eventually(
            () => running.Host.DeviceEventSink.DeviceEvents.Any(occurred =>
                occurred.Event.EventType == DeviceEventTypeTokens.CameraObjectDetected),
            "a later event");

        running.Host.Latest<CameraDevice>($"camera-{World.Doorbell}")!.Motion.Should().BeTrue();
        running.Host.DeviceEventSink.DeviceEvents.Should().ContainSingle(occurred =>
            occurred.Event.EventType == DeviceEventTypeTokens.CameraDoorbellPressed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_smart_detection_is_reported_once_per_recognised_object_with_the_console_event_id(bool partialUpdates)
    {
        await using var running = await DirectPlugin.StartConnectedAsync();
        running.Simulator.PartialEventUpdates = partialUpdates;
        var source = $"camera-{World.Driveway}";

        var detection = await running.Simulator.StartEventAsync("smartDetectZone", World.Driveway, "person");
        await running.Simulator.UpdateEventAsync(detection, new JsonObject { ["smartDetectTypes"] = new JsonArray("person", "vehicle") });
        await running.Simulator.EndEventAsync(detection);
        await running.Simulator.EndEventAsync(detection);
        var marker = await running.Simulator.StartEventAsync("smartDetectLine", World.Driveway, "animal");

        await Awaiting.Eventually(() => Detections(running, source).Any(found => found.EventId == marker), "the last detection");
        Detections(running, source).Should().BeEquivalentTo(
        [
            (detection, "person"), (detection, "vehicle"), (marker, "animal"),
        ]);
    }

    private static List<(string? EventId, string? ObjectClass)> Detections(DirectPlugin running, string source)
        => running.Host.DeviceEventSink.DeviceEvents
            .Where(occurred => occurred.DeviceSourceId == source
                && occurred.Event.EventType == DeviceEventTypeTokens.CameraObjectDetected)
            .Select(occurred => (occurred.Event.Payload.EventId, occurred.Event.Payload.ObjectClass))
            .ToList();

    [Fact]
    public async Task A_detection_that_arrives_already_ended_is_still_reported()
    {
        await using var running = await DirectPlugin.StartConnectedAsync();

        await running.Simulator.SendEventAsync(new JsonObject
        {
            ["type"] = "update",
            ["item"] = new JsonObject
            {
                ["id"] = "67a00000000000000000beef", ["modelKey"] = "event", ["type"] = "smartDetectZone",
                ["start"] = 1766800000000, ["end"] = 1766800006000, ["device"] = World.Doorbell,
                ["smartDetectTypes"] = new JsonArray("package"),
            },
        });

        var reported = await Awaiting.Eventually(
            () => running.Host.DeviceEventSink.DeviceEvents.FirstOrDefault(occurred =>
                occurred.Event.EventType == DeviceEventTypeTokens.CameraObjectDetected),
            "the package detection");
        reported.DeviceSourceId.Should().Be($"camera-{World.Doorbell}");
        reported.Event.Payload.ObjectClass.Should().Be("package");
        reported.Event.OccurredAtUtc.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(1766800000000));
        reported.ObservedAtUtc.Should().Be(reported.Event.OccurredAtUtc);
    }

    [Fact]
    public async Task A_ring_and_a_heard_sound_are_reported_as_their_own_events()
    {
        await using var running = await DirectPlugin.StartConnectedAsync();

        await running.Simulator.StartEventAsync("ring", World.Doorbell);
        await running.Simulator.StartEventAsync("smartAudioDetect", World.Driveway, "alrmBabyCry");

        var sound = await Awaiting.Eventually(
            () => running.Host.DeviceEventSink.DeviceEvents.FirstOrDefault(occurred =>
                occurred.Event.EventType == DeviceEventTypeTokens.CameraSoundDetected),
            "the sound detection");
        sound.DeviceSourceId.Should().Be($"camera-{World.Driveway}");
        sound.Event.Payload.SoundClass.Should().Be("crying");
        running.Host.DeviceEventSink.DeviceEvents.Should().ContainSingle(occurred =>
            occurred.DeviceSourceId == $"camera-{World.Doorbell}"
            && occurred.Event.EventType == DeviceEventTypeTokens.CameraDoorbellPressed);
    }

    [Fact]
    public async Task Turning_the_floodlight_on_and_dimming_it_is_one_patch_and_comes_back_as_state()
    {
        await using var running = await RunningPlugin.StartAsync();

        await ((IInputPlugin)running.Plugin).SendDeviceCommandAsync($"light-{World.Floodlight}", new DeviceCommand(DeviceType.Light,
        [
            DeviceCommandValue.Toggle("light.isOn", true), DeviceCommandValue.Number("light.brightness", 100),
        ]), CancellationToken.None);

        running.Simulator.Requests.Should().ContainSingle().Which.Should().Match<SimulatedRequest>(request =>
            request.Method == "PATCH" && request.Path == $"/lights/{World.Floodlight}");
        JsonNode.Parse(running.Simulator.Requests.Single().Body)!.ToJsonString().Should().Be(
            """{"isLightForceEnabled":true,"lightDeviceSettings":{"isIndicatorEnabled":true,"pirDuration":15000,"pirSensitivity":50,"ledLevel":6}}""");
        await running.Host.EventuallyState<LightDevice>(
            $"light-{World.Floodlight}", light => light.IsOn && light.Brightness == 100, "the light to read on at full level");
    }

    [Fact]
    public async Task Camera_settings_are_written_through_the_console_and_come_back_as_state()
    {
        await using var running = await DirectPlugin.StartConnectedAsync();

        await ((IInputPlugin)running.Plugin).SendDeviceCommandAsync($"camera-{World.Driveway}", new DeviceCommand(DeviceType.Camera,
        [
            DeviceCommandValue.Toggle("camera.hdrMode", false),
            DeviceCommandValue.Toggle("camera.statusLight", false),
            DeviceCommandValue.Number("camera.microphoneVolume", 35),
        ]), CancellationToken.None);

        JsonNode.Parse(running.Simulator.Requests.Single().Body)!.ToJsonString().Should().Be(
            """{"hdrType":"off","ledSettings":{"isEnabled":false},"micVolume":35}""");
        await running.Host.EventuallyState<CameraDevice>(
            $"camera-{World.Driveway}",
            camera => camera.HdrMode == false && camera.StatusLight == false && camera.MicrophoneVolume == 35,
            "the camera settings to be read back");
    }

    [Fact]
    public async Task A_command_the_console_cannot_carry_out_is_refused_before_anything_is_sent()
    {
        await using var running = await DirectPlugin.StartConnectedAsync();

        var half = () => ((IInputPlugin)running.Plugin).SendDeviceCommandAsync($"camera-{World.Driveway}", new DeviceCommand(DeviceType.Camera,
        [
            DeviceCommandValue.Toggle("camera.statusLight", false), DeviceCommandValue.Number("camera.pan", 10),
        ]), CancellationToken.None);
        var sensor = () => ((IInputPlugin)running.Plugin).SendDeviceCommandAsync($"sensor-{World.BackDoor}",
            DeviceCommand.Single(DeviceType.Sensor, DeviceCommandValue.Toggle("sensor.contactOpen", true)), CancellationToken.None);
        var stranger = () => ((IInputPlugin)running.Plugin).SendDeviceCommandAsync("camera-../../nvrs",
            DeviceCommand.Single(DeviceType.Camera, DeviceCommandValue.Toggle("camera.statusLight", true)), CancellationToken.None);
        var dark = () => ((IInputPlugin)running.Plugin).SendDeviceCommandAsync($"light-{World.Floodlight}",
            DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Number("light.brightness", 0)), CancellationToken.None);

        (await dark.Should().ThrowAsync<ArgumentException>()).WithMessage("*from 17 to 100*nothing was sent*");
        (await half.Should().ThrowAsync<ArgumentException>()).WithMessage("*camera.pan*nothing was sent*");
        await sensor.Should().ThrowAsync<ArgumentException>();
        await stranger.Should().ThrowAsync<ArgumentException>();
        running.Simulator.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_command_the_console_refuses_fails_with_the_console_reason()
    {
        await using var running = await DirectPlugin.StartConnectedAsync();

        var unknown = () => ((IInputPlugin)running.Plugin).SendDeviceCommandAsync("light-000000000000000000000000",
            DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true)), CancellationToken.None);

        (await unknown.Should().ThrowAsync<Exception>()).WithMessage("*HTTP 404*No entry 000000000000000000000000 in lights*");
    }

    [Fact]
    public async Task The_media_plane_is_given_the_best_stream_the_console_has_switched_on()
    {
        await using var running = await DirectPlugin.StartConnectedAsync();
        var plane = (ICameraPlaneIngestSource)running.Plugin;

        var high = await plane.GetPlaneIngestAsync($"camera-{World.Driveway}");
        var medium = await plane.GetPlaneIngestAsync($"camera-{World.Doorbell}");
        var none = await plane.GetPlaneIngestAsync($"camera-{World.Shed}");
        var notACamera = await plane.GetPlaneIngestAsync($"light-{World.Floodlight}");

        high!.Address.Should().Be(new Uri("rtsps://127.0.0.1:7441/5nPr7RCmueGTKMP7?enableSrtp"));
        high.Kind.Should().Be(CameraPlaneIngestKind.Pull);
        medium!.Address.Should().Be(new Uri("rtsps://127.0.0.1:7441/Qm3xTz81LpVc04Ya?enableSrtp"));
        (none, notACamera).Should().Be((null, null));
        running.Simulator.Requests.Should().BeEmpty("the plugin never switches a stream on by itself");
    }

    [Fact]
    public async Task The_media_plane_dials_the_console_under_the_configured_name_its_certificate_is_issued_for()
    {
        await using var running = await RunningPlugin.StartAsync(configuration =>
            configuration[ProtectConfiguration.ControllerUrlKey] =
                configuration[ProtectConfiguration.ControllerUrlKey].Replace("127.0.0.1", "localhost"));

        var ingest = await ((ICameraPlaneIngestSource)running.Plugin).GetPlaneIngestAsync($"camera-{World.Driveway}");

        ingest!.Address.Should().Be(new Uri("rtsps://localhost:7441/5nPr7RCmueGTKMP7?enableSrtp"));
    }

    [Fact]
    public async Task The_snapshot_origin_of_a_camera_fetches_a_picture_from_the_console()
    {
        await using var running = await RunningPlugin.StartAsync();

        var origin = await ((ICameraMediaSource)running.Plugin).GetMediaOriginAsync($"camera-{World.Driveway}");

        origin!.SupportsMse.Should().BeFalse();
        using var http = new PinningEgress().CreateHttpClient(new PluginHttpClientOptions
        {
            TrustedCertificates = new Dictionary<string, PluginTrustedCertificate>
            {
                ["127.0.0.1"] = new() { Sha256Thumbprints = [running.Simulator.CertificateSha256] },
            },
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, origin.ResolveSnapshotUri());
        foreach (var (name, value) in origin.Headers)
        {
            request.Headers.Add(name, value);
        }

        using var response = await http.SendAsync(request);
        response.Content.Headers.ContentType!.MediaType.Should().Be("image/jpeg");
        (await response.Content.ReadAsByteArrayAsync()).Should().StartWith(new byte[] { 0xFF, 0xD8 });
    }

    [Fact]
    public async Task A_resync_declares_and_publishes_every_connected_device_again()
    {
        await using var running = await DirectPlugin.StartConnectedAsync();
        running.Host.DeviceEventSink.Reset();

        await ((IInputPlugin)running.Plugin).TriggerResyncAsync(CancellationToken.None);

        running.Host.DeviceEventSink.Discovered.Should().HaveCount(5, "the camera already reported offline is left alone");
        running.Host.DeviceEventSink.CanonicalStateChanges.Should().HaveCount(5);
    }

    [Fact]
    public async Task A_device_adopted_or_removed_on_the_console_appears_and_disappears()
    {
        await using var running = await DirectPlugin.StartConnectedAsync();
        var adopted = (JsonObject)JsonNode.Parse(
            """
            {"id":"66d025b301ebc903e80003f1","modelKey":"light","state":"CONNECTED","name":"Porch","type":"UP FloodLight",
             "guid":null,"mac":"D021F9000021","lightModeSettings":{"mode":"off","enableAt":"fulltime"},
             "lightDeviceSettings":{"isIndicatorEnabled":true,"pirDuration":15000,"pirSensitivity":50,"ledLevel":6},
             "isDark":false,"isLightOn":true,"isLightForceEnabled":true,"lastMotion":null,"isPirMotionDetected":false,"camera":null}
            """)!;

        await running.Simulator.AddDeviceAsync("lights", adopted);
        await running.Host.EventuallyState<LightDevice>(
            "light-66d025b301ebc903e80003f1", light => light.IsOn && light.Brightness == 100, "the adopted light");
        await Awaiting.Eventually(
            () => running.Plugin.GetHealth().Message!.Contains("2 light(s)"), "the health report to count the adopted light");

        await running.Simulator.RemoveDeviceAsync("lights", "66d025b301ebc903e80003f1");
        await Awaiting.Eventually(
            () => running.Host.DeviceEventSink.Removed.Contains("light-66d025b301ebc903e80003f1"), "the removal");
    }
}
