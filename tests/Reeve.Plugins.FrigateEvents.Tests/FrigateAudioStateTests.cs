using AwesomeAssertions;
using Xunit;

namespace Reeve.Plugins.FrigateEvents.Frigate.Tests;

public class FrigateAudioStateTests
{
    private readonly FrigateAudioState _state = new();

    [Fact]
    public void Reports_a_sound_on_the_edge_that_started_it()
        => _state.Apply("bark", "ON").SoundStarted.Should().Be("bark");

    [Fact]
    public void Reports_a_sound_once_however_often_the_topic_repeats_itself()
    {
        _state.Apply("bark", "ON");

        _state.Apply("bark", "ON").SoundStarted.Should().BeNull();
        _state.Apply("bark", "ON").SoundStarted.Should().BeNull();
    }

    [Fact]
    public void Reports_the_same_sound_again_once_it_has_stopped()
    {
        _state.Apply("bark", "ON");
        _state.Apply("bark", "OFF");

        _state.Apply("bark", "ON").SoundStarted.Should().Be("bark");
    }

    [Fact]
    public void Reports_two_different_sounds_heard_at_once()
    {
        _state.Apply("bark", "ON").SoundStarted.Should().Be("bark");
        _state.Apply("crying", "ON").SoundStarted.Should().Be("crying");
    }

    [Theory]
    [InlineData("")]
    [InlineData("MAYBE")]
    public void Says_nothing_about_a_value_it_does_not_understand(string payload)
        => _state.Apply("bark", payload).Should().Be(default(FrigateAudioOutcome));

    [Theory]
    [InlineData("set")]
    [InlineData("state")]
    [InlineData("dBFS")]
    [InlineData("rms")]
    public void Never_mistakes_one_of_frigates_own_levels_for_a_sound(string suffix)
        => _state.Apply(suffix, "ON").SoundStarted.Should().BeNull();

    [Fact]
    public void Frigates_any_sound_topic_is_not_a_sound_of_its_own()
    {
        _state.Apply("all", "ON").SoundStarted.Should().BeNull();
        _state.Apply("crying", "ON").SoundStarted.Should().Be("crying");
    }

    [Fact]
    public void Follows_frigates_own_audio_detection_switch()
    {
        _state.Detection.Should().BeNull("Frigate has not said, which is not the same as saying no");

        _state.Apply("state", "OFF").DetectionStateChanged.Should().BeTrue();
        _state.Detection.Should().BeFalse();

        _state.Apply("state", "OFF").DetectionStateChanged.Should().BeFalse("nothing changed");
        _state.Apply("state", "ON").DetectionStateChanged.Should().BeTrue();
        _state.Detection.Should().BeTrue();
    }

    [Fact]
    public void Reports_speech_starting_as_a_sound_of_its_own()
        => _state.Apply("speech", "ON").SoundStarted.Should().Be("speech");

    [Fact]
    public void Frigates_transcription_topic_is_ignored_rather_than_read_as_a_sound()
    {
        _state.Apply("transcription", "is anybody home").SoundStarted.Should().BeNull();
        _state.Apply("transcription", "ON").SoundStarted.Should().BeNull();
    }
}
