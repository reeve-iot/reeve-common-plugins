using System.Text.Json.Nodes;
using Reeve.Contracts;

namespace Reeve.Plugins.UniFiProtect.Tests;

public sealed class ProtectEventTrackerTests
{
    private sealed class SteppedClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.FromUnixTimeSeconds(1_766_800_000);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static JsonObject Item(string id, string? type = null, string? device = "cam", long? end = null, params string[] detected)
    {
        var item = new JsonObject { ["id"] = id, ["modelKey"] = "event" };
        if (type is not null)
        {
            item["type"] = type;
            item["device"] = device;
            item["start"] = 1_766_800_000_000;
        }

        if (end is not null)
        {
            item["end"] = end;
        }

        if (detected.Length > 0)
        {
            item["smartDetectTypes"] = new JsonArray(detected.Select(name => (JsonNode)name).ToArray());
        }

        return item;
    }

    [Fact]
    public void Motion_lasts_from_the_first_open_motion_event_to_the_end_of_the_last()
    {
        var tracker = new ProtectEventTracker(new SteppedClock());

        tracker.Apply(Item("a", "motion")).MotionChangedCameraId.Should().Be("cam");
        tracker.Apply(Item("b", "motion")).MotionChangedCameraId.Should().BeNull();
        tracker.Apply(Item("a", end: 1)).MotionChangedCameraId.Should().BeNull();
        tracker.HasMotion("cam").Should().BeTrue();
        tracker.Apply(Item("b", end: 2)).MotionChangedCameraId.Should().Be("cam");
        tracker.HasMotion("cam").Should().BeFalse();
    }

    [Fact]
    public void A_partial_update_for_an_event_never_seen_is_ignored()
    {
        var tracker = new ProtectEventTracker(new SteppedClock());

        var change = tracker.Apply(Item("never-seen", end: 5));

        change.Should().Be(TrackedChange.None);
        tracker.CamerasInMotion().Should().BeEmpty();
    }

    [Fact]
    public void An_object_is_reported_once_however_often_the_console_repeats_or_closes_the_event()
    {
        var tracker = new ProtectEventTracker(new SteppedClock());

        var first = tracker.Apply(Item("d", "smartDetectZone", detected: "person"));
        var grown = tracker.Apply(Item("d", detected: ["person", "vehicle"]));
        var closed = tracker.Apply(Item("d", end: 9, detected: ["person", "vehicle"]));
        var replayed = tracker.Apply(Item("d", "smartDetectZone", end: 9, detected: ["person", "vehicle"]));

        first.Signals.Should().ContainSingle().Which.Event.Payload.ObjectClass.Should().Be("person");
        grown.Signals.Should().ContainSingle().Which.Event.Payload.ObjectClass.Should().Be("vehicle");
        closed.Signals.Should().BeEmpty();
        replayed.Signals.Should().BeEmpty();
    }

    [Fact]
    public void A_detection_carries_the_console_start_time_and_event_id()
    {
        var tracker = new ProtectEventTracker(new SteppedClock());

        var signal = tracker.Apply(Item("evt-1", "smartDetectLine", detected: "licensePlate")).Signals.Single();

        signal.CameraId.Should().Be("cam");
        signal.Event.EventType.Should().Be(DeviceEventTypeTokens.CameraObjectDetected);
        signal.Event.Payload.Should().Match<DeviceEventPayload>(payload =>
            payload.ObjectClass == "license_plate" && payload.EventId == "evt-1");
        signal.Event.OccurredAtUtc.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(1_766_800_000_000));
    }

    [Fact]
    public void A_type_the_console_names_but_the_vocabulary_does_not_know_is_left_out()
    {
        var tracker = new ProtectEventTracker(new SteppedClock());

        tracker.Apply(Item("d", "smartDetectZone", detected: ["unicorn", "animal"])).Signals
            .Should().ContainSingle().Which.Event.Payload.ObjectClass.Should().Be("animal");
        tracker.Apply(Item("s", "smartAudioDetect", detected: ["alrmUnknown", "alrmGlassBreak"])).Signals
            .Should().ContainSingle().Which.Event.Payload.SoundClass.Should().Be("glass_break");
    }

    [Fact]
    public void Events_of_sensors_and_lights_are_not_tracked()
    {
        var tracker = new ProtectEventTracker(new SteppedClock());

        tracker.Apply(Item("m", "sensorMotion", device: "sensor")).Should().Be(TrackedChange.None);
        tracker.Apply(Item("l", "lightMotion", device: "light")).Should().Be(TrackedChange.None);
        tracker.CamerasInMotion().Should().BeEmpty();
    }

    [Fact]
    public void A_motion_event_the_console_never_ends_expires_after_ten_silent_minutes()
    {
        var clock = new SteppedClock();
        var tracker = new ProtectEventTracker(clock);
        tracker.Apply(Item("stuck", "motion"));

        clock.Now += ProtectEventTracker.OpenEventLifetime - TimeSpan.FromSeconds(1);
        tracker.ExpireStale().Should().BeEmpty();
        clock.Now += TimeSpan.FromSeconds(1);

        tracker.ExpireStale().Should().Equal("cam");
        tracker.HasMotion("cam").Should().BeFalse();
    }

    [Fact]
    public void Forgetting_motion_ends_it_and_still_knows_what_was_announced()
    {
        var tracker = new ProtectEventTracker(new SteppedClock());
        tracker.Apply(Item("m", "motion"));
        tracker.Apply(Item("r", "ring"));
        tracker.Apply(Item("d", "smartDetectZone", detected: "person"));

        tracker.ForgetMotion();

        tracker.CamerasInMotion().Should().BeEmpty();
        tracker.Apply(Item("r", "ring", end: 3)).Signals.Should().BeEmpty();
        tracker.Apply(Item("d", "smartDetectZone", end: 3, detected: "person")).Signals.Should().BeEmpty();
        tracker.Apply(Item("m", "motion")).MotionChangedCameraId.Should().Be("cam");
    }

    [Fact]
    public void A_ring_is_announced_once()
    {
        var tracker = new ProtectEventTracker(new SteppedClock());

        tracker.Apply(Item("r", "ring")).Signals.Should().ContainSingle()
            .Which.Event.EventType.Should().Be(DeviceEventTypeTokens.CameraDoorbellPressed);
        tracker.Apply(Item("r", "ring")).Signals.Should().BeEmpty();
        tracker.Apply(Item("r", end: 3)).Signals.Should().BeEmpty();
    }
}
