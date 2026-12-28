using AwesomeAssertions;
using Xunit;

namespace Reeve.Plugins.FrigateEvents.Frigate.Tests;

public class CameraEventFeedConfigurationTests
{
    private static Dictionary<string, string> Configured() => new()
    {
        ["MqttHost"] = "192.0.2.30",
        ["FrigateCameraName"] = "terrace",
    };

    [Fact]
    public void An_absent_block_is_no_feed_and_no_complaint()
    {
        CameraEventFeedConfiguration.TryRead(new Dictionary<string, string>(), out var feed, out var errors)
            .Should().BeTrue();
        feed.Should().BeNull();
        errors.Should().BeEmpty();
    }

    [Fact]
    public void Reads_the_minimal_feed_with_the_documented_defaults()
    {
        CameraEventFeedConfiguration.TryRead(Configured(), out var feed, out var errors).Should().BeTrue();

        feed!.MqttHost.Should().Be("192.0.2.30");
        feed.CameraKey.Should().Be("terrace");
        feed.MqttPort.Should().Be(1883);
        feed.TopicPrefix.Should().Be("frigate");
        feed.MqttUseTls.Should().BeFalse();
        feed.UseMqtt5.Should().BeFalse();
        feed.MqttUsername.Should().BeNull();
        feed.MqttPassword.Should().BeNull();
        errors.Should().BeEmpty();
    }

    [Fact]
    public void Reads_every_optional_field()
    {
        var raw = Configured();
        raw["MqttPort"] = "8883";
        raw["MqttUsername"] = "reeve";
        raw["MqttPassword"] = " spaced ";
        raw["MqttUseTls"] = "true";
        raw["UseMqtt5"] = "true";
        raw["TopicPrefix"] = "cameras/frigate/";

        CameraEventFeedConfiguration.TryRead(raw, out var feed, out var errors).Should().BeTrue();

        feed!.MqttPort.Should().Be(8883);
        feed.MqttUsername.Should().Be("reeve");
        feed.MqttPassword.Should().Be(" spaced ", "whitespace can be part of a password");
        feed.MqttUseTls.Should().BeTrue();
        feed.UseMqtt5.Should().BeTrue();
        feed.TopicPrefix.Should().Be("cameras/frigate/");
        errors.Should().BeEmpty();
    }

    [Fact]
    public void A_broker_without_a_camera_key_is_refused_rather_than_ignored()
    {
        var raw = new Dictionary<string, string> { ["MqttHost"] = "192.0.2.30" };

        CameraEventFeedConfiguration.TryRead(raw, out var feed, out var errors).Should().BeFalse();
        feed.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().Contain("FrigateCameraName");
    }

    [Fact]
    public void A_camera_key_without_a_broker_is_refused_rather_than_ignored()
    {
        var raw = new Dictionary<string, string> { ["FrigateCameraName"] = "terrace" };

        CameraEventFeedConfiguration.TryRead(raw, out var feed, out var errors).Should().BeFalse();
        feed.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().Contain("MqttHost");
    }

    [Theory]
    [InlineData("MqttPort")]
    [InlineData("MqttUsername")]
    [InlineData("MqttPassword")]
    [InlineData("MqttUseTls")]
    [InlineData("UseMqtt5")]
    [InlineData("TopicPrefix")]
    public void An_optional_field_on_its_own_is_refused_too(string key)
    {
        var raw = new Dictionary<string, string> { [key] = key == "MqttPort" ? "1883" : "x" };

        CameraEventFeedConfiguration.TryRead(raw, out var feed, out _).Should().BeFalse();
        feed.Should().BeNull();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("not a port")]
    public void Refuses_a_port_outside_the_range(string port)
    {
        var raw = Configured();
        raw["MqttPort"] = port;

        CameraEventFeedConfiguration.TryRead(raw, out var feed, out var errors).Should().BeFalse();
        feed.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().Contain("MqttPort");
    }

    [Theory]
    [InlineData("broker.local:1884")]
    [InlineData("mqtt://broker.local")]
    [InlineData("broker.local/frigate")]
    public void Refuses_a_broker_address_that_is_not_a_bare_host(string host)
    {
        var raw = Configured();
        raw["MqttHost"] = host;

        CameraEventFeedConfiguration.TryRead(raw, out var feed, out var errors).Should().BeFalse();
        feed.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().Contain("MqttHost");
    }

    [Theory]
    [InlineData("broker.local")]
    [InlineData("192.0.2.30")]
    [InlineData("fd00::30")]
    public void Reads_a_bare_broker_host(string host)
    {
        var raw = Configured();
        raw["MqttHost"] = host;

        CameraEventFeedConfiguration.TryRead(raw, out var feed, out var errors).Should().BeTrue();
        feed!.MqttHost.Should().Be(host);
        errors.Should().BeEmpty();
    }

    [Fact]
    public void Strips_the_brackets_of_an_IPv6_broker_host()
    {
        var raw = Configured();
        raw["MqttHost"] = "[fd00::30]";

        CameraEventFeedConfiguration.TryRead(raw, out var feed, out var errors).Should().BeTrue();
        feed!.MqttHost.Should().Be("fd00::30");
        errors.Should().BeEmpty();
    }

    [Fact]
    public void Refuses_a_non_boolean_tls_flag()
    {
        var raw = Configured();
        raw["MqttUseTls"] = "yes";

        CameraEventFeedConfiguration.TryRead(raw, out var feed, out var errors).Should().BeFalse();
        feed.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().Contain("MqttUseTls");
    }

    [Theory]
    [InlineData("+")]
    [InlineData("#")]
    public void Refuses_a_wildcard_in_the_prefix(string wildcard)
    {
        var raw = Configured();
        raw["TopicPrefix"] = "frigate" + wildcard;

        CameraEventFeedConfiguration.TryRead(raw, out var feed, out var errors).Should().BeFalse();
        feed.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().Contain("TopicPrefix");
    }

    [Theory]
    [InlineData("front/door")]
    [InlineData("front+door")]
    [InlineData("front#door")]
    public void Refuses_a_camera_key_that_is_not_one_topic_level(string key)
    {
        var raw = Configured();
        raw["FrigateCameraName"] = key;

        CameraEventFeedConfiguration.TryRead(raw, out var feed, out var errors).Should().BeFalse();
        feed.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().Contain("FrigateCameraName");
    }

    [Fact]
    public void Reports_every_problem_at_once_rather_than_the_first()
    {
        var raw = Configured();
        raw["MqttPort"] = "0";
        raw["MqttUseTls"] = "yes";

        CameraEventFeedConfiguration.TryRead(raw, out _, out var errors).Should().BeFalse();
        errors.Should().HaveCount(2);
    }

    [Fact]
    public void A_feed_asks_for_no_sounds_unless_told_to()
    {
        CameraEventFeedConfiguration.TryRead(Configured(), out var feed, out _).Should().BeTrue();

        feed!.SoundDetection.Should().BeFalse();
    }

    [Fact]
    public void Reads_the_audio_switch()
    {
        var raw = Configured();
        raw["SoundDetection"] = "true";

        CameraEventFeedConfiguration.TryRead(raw, out var feed, out var errors).Should().BeTrue();

        feed!.SoundDetection.Should().BeTrue();
        errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void Reads_report_motion_switch(string? value, bool expected)
    {
        var raw = Configured();
        if (value is not null) raw["ReportMotion"] = value;
        CameraEventFeedConfiguration.TryRead(raw, out var feed, out var errors).Should().BeTrue();
        feed!.ReportMotion.Should().Be(expected);
        errors.Should().BeEmpty();
    }

    [Fact]
    public void Invalid_report_motion_is_named_and_enabled_motion_requires_a_broker()
    {
        var raw = Configured();
        raw["ReportMotion"] = "maybe";
        CameraEventFeedConfiguration.TryRead(raw, out _, out var errors).Should().BeFalse();
        errors.Should().ContainSingle().Which.Should().Contain("ReportMotion");
        CameraEventFeedConfiguration.TryRead(new Dictionary<string, string> { ["ReportMotion"] = "true" },
            out var feed, out errors).Should().BeFalse();
        feed.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().Contain("ReportMotion");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public void Absent_or_false_motion_switch_alone_is_not_a_feed(string? value)
    {
        var raw = new Dictionary<string, string>();
        if (value is not null) raw["ReportMotion"] = value;
        CameraEventFeedConfiguration.TryRead(raw, out var feed, out var errors).Should().BeTrue();
        feed.Should().BeNull();
        errors.Should().BeEmpty();
    }

    [Fact]
    public void A_withdrawn_speech_switch_left_in_a_saved_config_is_ignored()
    {
        var raw = Configured();
        raw["SoundDetection"] = "true";
        raw["SpeechTranscription"] = "true";

        CameraEventFeedConfiguration.TryRead(raw, out var feed, out var errors).Should().BeTrue();

        feed!.SoundDetection.Should().BeTrue();
        errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("SoundDetection")]
    public void A_switch_left_behind_reading_false_is_still_no_feed_at_all(string key)
    {
        var raw = new Dictionary<string, string> { [key] = "false" };

        CameraEventFeedConfiguration.TryRead(raw, out var feed, out var errors).Should().BeTrue();
        feed.Should().BeNull();
        errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("SoundDetection")]
    public void A_switch_turned_on_without_a_broker_is_refused(string key)
    {
        var raw = new Dictionary<string, string> { [key] = "true" };

        CameraEventFeedConfiguration.TryRead(raw, out var feed, out var errors).Should().BeFalse();
        feed.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().Contain(key);
    }


    [Fact]
    public void Refuses_a_switch_that_is_not_true_or_false()
    {
        var raw = Configured();
        raw["SoundDetection"] = "yes";

        CameraEventFeedConfiguration.TryRead(raw, out _, out var errors).Should().BeFalse();
        errors.Should().ContainSingle().Which.Should().Contain("SoundDetection");
    }

    [Fact]
    public void The_tls_box_left_behind_reading_false_is_still_no_feed_at_all()
    {
        var raw = new Dictionary<string, string> { ["MqttUseTls"] = "false" };

        CameraEventFeedConfiguration.TryRead(raw, out var feed, out var errors).Should().BeTrue();
        feed.Should().BeNull();
        errors.Should().BeEmpty();
    }

    [Fact]
    public void A_camera_carrying_only_the_declared_defaults_wants_no_feed()
    {
        var raw = new Dictionary<string, string>
        {
            ["MqttHost"] = string.Empty,
            ["FrigateCameraName"] = string.Empty,
            ["MqttPort"] = string.Empty,
            ["MqttUsername"] = string.Empty,
            ["MqttPassword"] = string.Empty,
            ["TopicPrefix"] = string.Empty,
            ["MqttUseTls"] = "false",
            ["SoundDetection"] = "false",
        };

        CameraEventFeedConfiguration.TryRead(raw, out var feed, out var errors).Should().BeTrue();
        feed.Should().BeNull();
        errors.Should().BeEmpty();
    }

    [Fact]
    public void The_tls_box_turned_on_without_a_broker_is_refused()
    {
        var raw = new Dictionary<string, string> { ["MqttUseTls"] = "true" };

        CameraEventFeedConfiguration.TryRead(raw, out var feed, out var errors).Should().BeFalse();
        feed.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().Contain("MqttUseTls");
    }
}
