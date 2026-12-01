using AwesomeAssertions;
using Xunit;

namespace Reeve.Plugins.FrigateEvents.Frigate.Tests;

public class HostileInputTests
{
    [Fact]
    public void The_broker_password_never_shows_in_the_feed_description()
    {
        CameraEventFeedConfiguration.TryRead(new Dictionary<string, string>
        {
            ["MqttHost"] = "192.0.2.30",
            ["FrigateCameraName"] = "terrace",
            ["MqttUsername"] = "frigate",
            ["MqttPassword"] = "hunter2-secret",
        }, out var feed, out _).Should().BeTrue();

        var text = feed!.ToString();

        text.Should().NotContain("hunter2-secret");
        text.Should().Contain("MqttPassword = ***").And.Contain("MqttUsername = frigate").And.Contain("CameraKey = terrace");
    }

    [Fact]
    public void Sounds_left_on_past_the_tracking_limit_do_not_silence_a_real_one()
    {
        var state = new FrigateAudioState();
        for (var i = 0; i < 64; i++)
            state.Apply($"junk{i}", "ON");

        state.Apply("bark", "ON").SoundStarted.Should().Be("bark", "the sound that started longest ago is forgotten instead");
        state.Apply("bark", "ON").SoundStarted.Should().BeNull("bark is now tracked and deduplicated");
        state.Apply("junk63", "ON").SoundStarted.Should().BeNull("recent sounds are still tracked");
    }

    [Fact]
    public void A_sound_label_past_the_length_limit_is_ignored()
        => new FrigateAudioState().Apply(new string('a', FrigateAudioState.MaxLabelLength + 1), "ON").SoundStarted.Should().BeNull();

    [Theory]
    [InlineData("id")]
    [InlineData("camera")]
    [InlineData("label")]
    public void An_event_with_an_overlong_identifying_field_is_dropped(string field)
    {
        var values = new Dictionary<string, string> { ["id"] = "1", ["camera"] = "bench", ["label"] = "person" };
        values[field] = new string('x', FrigateEventMessage.MaxTextLength + 1);

        FrigateEventMessage.Parse(
            $$$"""{"type":"new","after":{"id":"{{{values["id"]}}}","camera":"{{{values["camera"]}}}","label":"{{{values["label"]}}}"}}""")
            .Should().BeNull();
    }

    [Fact]
    public void An_overlong_plate_is_not_read_and_zones_are_capped()
    {
        var zones = string.Join(",", Enumerable.Range(0, 100).Select(i => $"\"z{i}\""));
        var message = FrigateEventMessage.Parse(
            $$$"""{"type":"new","after":{"id":"1","camera":"gate","label":"car","recognized_license_plate":"{{{new string('A', 200)}}}","current_zones":[{{{zones}}}],"entered_zones":["{{{new string('z', 200)}}}"]}}""");

        message!.After.Plate.Should().BeNull();
        message.After.CurrentZones.Should().HaveCount(FrigateEventMessage.MaxZones);
        message.After.EnteredZones.Should().BeEmpty();
    }
}
