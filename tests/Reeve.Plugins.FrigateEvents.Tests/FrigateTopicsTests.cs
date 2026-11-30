using AwesomeAssertions;
using Xunit;

namespace Reeve.Plugins.FrigateEvents.Frigate.Tests;

public class FrigateTopicsTests
{
    private readonly FrigateTopics _topics = new("frigate", "bench");

    [Fact]
    public void Names_every_topic_it_subscribes_and_publishes()
    {
        _topics.Events.Should().Be("frigate/events");
        _topics.Available.Should().Be("frigate/available");
        _topics.Motion.Should().Be("frigate/bench/motion");
        _topics.MotionState.Should().Be("frigate/bench/motion/state");
        _topics.MotionThresholdState.Should().Be("frigate/bench/motion_threshold/state");
        _topics.DetectState.Should().Be("frigate/bench/detect/state");
        _topics.MotionSet.Should().Be("frigate/bench/motion/set");
        _topics.MotionThresholdSet.Should().Be("frigate/bench/motion_threshold/set");
    }

    [Fact]
    public void Honours_a_non_default_prefix()
        => new FrigateTopics("nvr", "bench").Events.Should().Be("nvr/events");

    [Fact]
    public void Subscriptions_names_exactly_what_the_bridge_must_subscribe_to()
        => _topics.SubscriptionsFor(withAudio: false).Should().Equal(
            _topics.Events, _topics.Available, _topics.Motion, _topics.MotionState,
            _topics.MotionThresholdState, _topics.DetectState);

    [Fact]
    public void Motion_adds_the_topics_that_answer_whether_motion_is_still_going()
    {
        _topics.SubscriptionsFor(withAudio: false, withMotion: true)
            .Should().Contain([_topics.CameraActivity, _topics.EnabledState]);
        _topics.SubscriptionsFor(withAudio: false)
            .Should().NotContain([_topics.CameraActivity, _topics.EnabledState]);
    }

    [Fact]
    public void Audio_is_subscribed_only_when_it_was_asked_for()
    {
        _topics.SubscriptionsFor(withAudio: false).Should().NotContain(_topics.Audio);
        _topics.SubscriptionsFor(withAudio: true).Should().Contain(_topics.Audio);
    }

    [Theory]
    [InlineData("frigate/bench/audio/bark", "bark")]
    [InlineData("frigate/bench/audio/state", "state")]
    [InlineData("frigate/bench/audio/transcription", "transcription")]
    public void Reads_the_audio_suffix_off_a_topic_it_owns(string topic, string expected)
        => _topics.AudioSuffix(topic).Should().Be(expected);

    [Theory]
    [InlineData("frigate/bench/motion")]
    [InlineData("frigate/other/audio/bark")]
    [InlineData("frigate/bench/audio_transcription/set")]
    [InlineData("frigate/bench/audio/deeper/still")]
    public void Reads_no_audio_suffix_off_a_topic_it_does_not(string topic)
        => _topics.AudioSuffix(topic).Should().BeNull();
}
