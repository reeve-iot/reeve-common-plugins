using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Plugins.FrigateEvents.Frigate.Tests;

public class FrigateEventProjectionTests
{
    [Fact]
    public void An_object_detection_becomes_the_canonical_event()
    {
        var message = FrigateEventMessage.Parse(
            """{"type":"new","after":{"id":"1.1-a","camera":"bench","label":"person","score":0.82,"current_zones":["driveway"],"entered_zones":["yard"]}}""")!;

        var occurred = FrigateEventProjection.ToObjectDetected(message);

        occurred!.EventType.Should().Be(DeviceEventTypeTokens.CameraObjectDetected);
        occurred.Payload.ObjectClass.Should().Be("person");
        occurred.Payload.Zone.Should().Be("driveway");
        occurred.Payload.Confidence.Should().BeApproximately(0.82, 0.001);
    }

    [Fact]
    public void A_captured_detection_carries_frigates_own_id_in_a_form_the_host_will_link()
    {
        var message = FrigateEventMessage.Parse(Fixture("frigate-events-new.json"))!;

        var occurred = FrigateEventProjection.ToObjectDetected(message)!;

        occurred.Payload.EventId.Should().Be(message.After.Id);
        CameraEventId.IsValid(occurred.Payload.EventId).Should().BeTrue();
    }

    private static string Fixture(string name)
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public void Only_the_first_message_about_a_tracked_object_is_an_event()
    {
        var gate = new FrigateDetectionGate();
        var first = FrigateEventMessage.Parse("""{"type":"new","after":{"id":"x","camera":"bench","label":"person"}}""")!;
        var update = FrigateEventMessage.Parse("""{"type":"update","after":{"id":"x","camera":"bench","label":"person"}}""")!;

        gate.TryAdmit(first.After.Id).Should().BeTrue();
        gate.TryAdmit(update.After.Id).Should().BeFalse();
    }

    [Fact]
    public void Releasing_an_admitted_id_lets_the_next_message_about_it_be_admitted_again()
    {
        var gate = new FrigateDetectionGate();
        var message = FrigateEventMessage.Parse("""{"type":"new","after":{"id":"x","camera":"bench","label":"person"}}""")!;

        gate.TryAdmit(message.After.Id).Should().BeTrue();
        gate.Release(message.After.Id);

        gate.TryAdmit(message.After.Id).Should().BeTrue();
    }

    [Fact]
    public void A_released_id_does_not_leave_a_second_copy_of_itself_in_the_window()
    {
        var gate = new FrigateDetectionGate();
        var retried = Message("retried");

        gate.TryAdmit(retried.After.Id).Should().BeTrue();
        gate.Release(retried.After.Id);
        gate.TryAdmit(retried.After.Id).Should().BeTrue();

        for (var i = 0; i < 63; i++)
        {
            gate.TryAdmit(Message($"other-{i}").After.Id).Should().BeTrue();
        }

        gate.TryAdmit(retried.After.Id).Should().BeFalse(
            "only 64 distinct objects have been seen, so the retried one is still inside the window");
    }

    private static FrigateEventMessage Message(string id)
        => FrigateEventMessage.Parse(
            $$$"""{"type":"update","after":{"id":"{{{id}}}","camera":"bench","label":"person"}}""")!;

    [Fact]
    public void What_frigate_calls_a_false_positive_is_not_a_detection()
        => FrigateEventProjection.ToObjectDetected(FrigateEventMessage.Parse(
            """{"type":"new","after":{"id":"x","camera":"bench","label":"person","false_positive":true}}""")!)
            .Should().BeNull();

    [Fact]
    public void An_object_with_no_label_is_not_a_detection()
        => FrigateEventProjection.ToObjectDetected(FrigateEventMessage.Parse(
            """{"type":"new","after":{"id":"x","camera":"bench","label":""}}""")!)
            .Should().BeNull();

    [Fact]
    public void A_payload_that_never_mentions_false_positive_is_a_detection()
        => FrigateEventProjection.ToObjectDetected(FrigateEventMessage.Parse(
            """{"type":"new","after":{"id":"x","camera":"bench","label":"person"}}""")!)
            .Should().NotBeNull();

    [Fact]
    public void A_heard_sound_is_projected_as_a_sound_and_never_as_a_sighting()
    {
        var occurred = FrigateEventProjection.ToSoundDetected("bark");

        occurred.EventType.Should().Be(DeviceEventTypeTokens.CameraSoundDetected);
        occurred.Payload.SoundClass.Should().Be("bark");
        occurred.Payload.ObjectClass.Should().BeNull("a bark behind the fence is not a dog in frame");
    }

    [Fact]
    public void A_heard_sound_claims_no_confidence_and_no_zone()
    {
        var occurred = FrigateEventProjection.ToSoundDetected("crying");

        occurred.Payload.Confidence.Should().BeNull();
        occurred.Payload.Zone.Should().BeNull();
    }
}
