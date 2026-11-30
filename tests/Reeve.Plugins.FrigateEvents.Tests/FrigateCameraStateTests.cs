using AwesomeAssertions;
using Xunit;

namespace Reeve.Plugins.FrigateEvents.Frigate.Tests;

public class FrigateCameraStateTests
{
    private readonly FrigateTopics _topics = new("frigate", "bench");

    [Fact]
    public void Motion_and_detection_are_two_different_topics()
    {
        var state = new FrigateCameraState();

        state.Apply(_topics, _topics.Motion, "ON").Should().BeTrue();
        state.Apply(_topics, _topics.MotionState, "OFF").Should().BeTrue();

        state.Motion.Should().BeTrue();
        state.MotionDetection.Should().BeFalse();
    }

    [Fact]
    public void Object_detection_is_carried_like_the_other_toggles()
    {
        var state = new FrigateCameraState();
        state.ObjectDetection.Should().BeNull();

        state.Apply(_topics, _topics.DetectState, "ON").Should().BeTrue();
        state.ObjectDetection.Should().BeTrue();

        state.Apply(_topics, _topics.DetectState, "OFF").Should().BeTrue();
        state.ObjectDetection.Should().BeFalse();
    }

    [Fact]
    public void Object_detection_is_not_motion_detection()
    {
        var state = new FrigateCameraState();

        state.Apply(_topics, _topics.DetectState, "ON");

        state.MotionDetection.Should().BeNull();
    }

    [Fact]
    public void Availability_comes_from_the_whole_frigate()
    {
        var state = new FrigateCameraState();
        state.Apply(_topics, _topics.Available, "online");
        state.Online.Should().BeTrue();
        state.Apply(_topics, _topics.Available, "offline");
        state.Online.Should().BeFalse();
        state.Apply(_topics, _topics.Available, "online");
        state.Apply(_topics, _topics.Available, "stopped");
        state.Online.Should().BeFalse("a Frigate that stopped cleanly says so instead of leaving a last will");
    }

    [Fact]
    public void Threshold_is_taken_as_reported()
    {
        var state = new FrigateCameraState();
        state.Apply(_topics, _topics.MotionThresholdState, "48");
        state.MotionThreshold.Should().Be(48);
    }

    [Fact]
    public void An_unchanged_threshold_repeat_is_not_a_change()
    {
        var state = new FrigateCameraState();
        state.Apply(_topics, _topics.MotionThresholdState, "48").Should().BeTrue();
        state.Apply(_topics, _topics.MotionThresholdState, "48").Should().BeFalse();
    }

    [Fact]
    public void An_unchanged_repeat_is_not_a_change()
    {
        var state = new FrigateCameraState();
        state.Apply(_topics, _topics.Motion, "ON").Should().BeTrue();
        state.Apply(_topics, _topics.Motion, "ON").Should().BeFalse();
    }

    [Fact]
    public void A_topic_for_another_camera_is_ignored()
        => new FrigateCameraState().Apply(_topics, "frigate/other/motion", "ON").Should().BeFalse();

    [Fact]
    public void A_payload_we_do_not_understand_leaves_the_field_alone()
    {
        var state = new FrigateCameraState();
        state.Apply(_topics, _topics.Motion, "ON");

        state.Apply(_topics, _topics.Motion, "MAYBE").Should().BeFalse();
        state.Motion.Should().BeTrue();
    }
}
