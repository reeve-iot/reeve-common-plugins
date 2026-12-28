using Reeve.Plugins.Shared.Mqtt;
using AwesomeAssertions;
using Reeve.Contracts;
using Xunit;

namespace Reeve.Plugins.FrigateEvents.Frigate.Tests;

public class FrigateMqttBridgeTests
{
    private static Func<DeviceEventOccurredEvent, DateTimeOffset?, Task> NoDetection() => (_, _) => Task.CompletedTask;

    [Fact]
    public async Task Subscribes_every_topic_it_needs()
    {
        var connection = new FakeMqttConnection();
        var bridge = new FrigateMqttBridge(
            connection, new FrigateTopics("frigate", "bench"), NoDetection());

        await bridge.StartAsync(CancellationToken.None);

        connection.IsConnected.Should().BeTrue();
        connection.SubscribedFilters.Should().BeEquivalentTo(
            new FrigateTopics("frigate", "bench").SubscriptionsFor(withAudio: false));
    }

    [Fact]
    public async Task A_cold_link_does_not_fail_the_start_and_the_audio_request_goes_out_on_the_first_message()
    {
        var connection = new FakeMqttConnection { PublishFault = new InvalidOperationException("The MQTT client is not connected.") };
        var bridge = new FrigateMqttBridge(
            connection, new FrigateTopics("frigate", "bench"), NoDetection(), new FrigateAudioOptions(SoundDetection: true));

        await bridge.StartAsync(CancellationToken.None);

        connection.RefusedPublishes.Should().Be(1, "the request is attempted at start, on the chance the link is already up");
        connection.Published.Should().BeEmpty();

        connection.PublishFault = null;
        await connection.DeliverAsync("frigate/available", "online");

        connection.Published.Should().ContainSingle(m => m.Topic == "frigate/bench/audio/set" && m.Payload == "ON");

        await connection.DeliverAsync("frigate/available", "online");
        connection.Published.Should().ContainSingle();
    }

    [Fact]
    public async Task Requests_the_broker_does_not_allow_are_not_repeated_with_every_message()
    {
        var refused = new List<string>();
        var connection = new FakeMqttConnection { PublishFault = new MqttPublishRefusedException("NotAuthorized") };
        var bridge = new FrigateMqttBridge(
            connection, new FrigateTopics("frigate", "bench"), NoDetection(), new FrigateAudioOptions(SoundDetection: true), reportMotion: true,
            requestRefused: (topic, _) => refused.Add(topic));

        await bridge.StartAsync(CancellationToken.None);
        var askedAtStart = connection.RefusedPublishes;
        for (var i = 0; i < 5; i++) await connection.DeliverAsync("frigate/bench/motion", "OFF");

        askedAtStart.Should().Be(2, "sounds and the current motion are asked for once each");
        connection.RefusedPublishes.Should().Be(askedAtStart);
        refused.Should().Equal("frigate/bench/audio/set", "frigate/onConnect");
        bridge.HasHeardBroker.Should().BeTrue();
    }

    [Fact]
    public async Task Nothing_heard_from_the_broker_is_visible_to_the_health_report()
    {
        var connection = new FakeMqttConnection();
        var bridge = new FrigateMqttBridge(
            connection, new FrigateTopics("frigate", "bench"), NoDetection());

        await bridge.StartAsync(CancellationToken.None);
        bridge.HasHeardBroker.Should().BeFalse("a subscribe that was accepted is not the same as a filter that works");

        await connection.DeliverAsync("frigate/available", "online");
        bridge.HasHeardBroker.Should().BeTrue();
    }

    [Fact]
    public async Task A_state_message_is_tracked_but_never_reported_as_an_event()
    {
        var connection = new FakeMqttConnection();
        var reported = 0;
        var bridge = new FrigateMqttBridge(
            connection, new FrigateTopics("frigate", "bench"),
            (_, _) => { reported++; return Task.CompletedTask; });

        await bridge.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("frigate/bench/motion", "ON");
        await connection.DeliverAsync("frigate/bench/motion", "ON");

        bridge.State.Motion.Should().BeTrue();
        reported.Should().Be(0);
    }

    [Fact]
    public async Task A_detection_for_another_camera_is_not_ours()
    {
        var connection = new FakeMqttConnection();
        var detections = 0;
        var bridge = new FrigateMqttBridge(
            connection, new FrigateTopics("frigate", "bench"),
            (_, _) => { detections++; return Task.CompletedTask; });

        await bridge.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("frigate/events",
            """{"type":"new","after":{"id":"1","camera":"garage","label":"person"}}""");

        detections.Should().Be(0);
    }

    [Fact]
    public async Task An_object_corrected_from_false_positive_still_fires_once()
    {
        var connection = new FakeMqttConnection();
        var detections = 0;
        var bridge = new FrigateMqttBridge(
            connection, new FrigateTopics("frigate", "bench"),
            (_, _) => { detections++; return Task.CompletedTask; });

        await bridge.StartAsync(CancellationToken.None);
        await connection.DeliverAsync("frigate/events",
            """{"type":"new","after":{"id":"1","camera":"bench","label":"person","false_positive":true}}""");
        await connection.DeliverAsync("frigate/events",
            """{"type":"update","after":{"id":"1","camera":"bench","label":"person","false_positive":false}}""");
        await connection.DeliverAsync("frigate/events",
            """{"type":"update","after":{"id":"1","camera":"bench","label":"person","false_positive":false}}""");

        detections.Should().Be(1);
    }

    [Fact]
    public async Task A_sink_that_fails_can_be_retried_by_the_next_message_about_the_same_object()
    {
        var connection = new FakeMqttConnection();
        var attempts = 0;
        var successes = 0;
        var bridge = new FrigateMqttBridge(
            connection, new FrigateTopics("frigate", "bench"), (_, _) =>
            {
                attempts++;
                if (attempts == 1)
                {
                    throw new InvalidOperationException("sink is down");
                }

                successes++;
                return Task.CompletedTask;
            });

        await bridge.StartAsync(CancellationToken.None);

        var first = () => connection.DeliverAsync("frigate/events",
            """{"type":"new","after":{"id":"1","camera":"bench","label":"person"}}""");
        await first.Should().ThrowAsync<InvalidOperationException>();

        await connection.DeliverAsync("frigate/events",
            """{"type":"update","after":{"id":"1","camera":"bench","label":"person"}}""");

        attempts.Should().Be(2);
        successes.Should().Be(1);
    }

    [Fact]
    public async Task Disposing_the_bridge_leaves_the_shared_connection_open()
    {
        var connection = new FakeMqttConnection();
        var bridge = new FrigateMqttBridge(
            connection, new FrigateTopics("frigate", "bench"), NoDetection());
        await bridge.StartAsync(CancellationToken.None);

        await bridge.DisposeAsync();

        connection.IsConnected.Should().BeTrue();
        connection.SubscribedFilters.Should().BeEmpty();
    }

    private static (FakeMqttConnection Connection, FrigateMqttBridge Bridge, List<DeviceEventOccurredEvent> Events)
        AudioBridge(bool sound = true)
    {
        var connection = new FakeMqttConnection();
        var events = new List<DeviceEventOccurredEvent>();
        var bridge = new FrigateMqttBridge(
            connection, new FrigateTopics("frigate", "bench"), (occurred, _) => { events.Add(occurred); return Task.CompletedTask; },
            new FrigateAudioOptions(sound));
        return (connection, bridge, events);
    }

    [Fact]
    public async Task Asking_for_no_audio_subscribes_none_of_it_and_publishes_nothing()
    {
        var (connection, bridge, _) = AudioBridge(sound: false);

        await bridge.StartAsync(CancellationToken.None);

        connection.SubscribedFilters.Should().NotContain("frigate/bench/audio/+");
        connection.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task Asking_for_audio_asks_frigate_to_switch_it_on()
    {
        var (connection, bridge, _) = AudioBridge();

        await bridge.StartAsync(CancellationToken.None);

        connection.SubscribedFilters.Should().Contain("frigate/bench/audio/+");
        connection.Published.Select(m => m.Topic).Should().Equal("frigate/bench/audio/set");
        connection.Published.Should().NotBeEmpty().And.OnlyContain(m => m.Payload == "ON");
    }

    [Fact]
    public async Task A_sound_frigate_heard_arrives_as_a_sound_and_not_as_something_seen()
    {
        var (connection, bridge, events) = AudioBridge();
        await bridge.StartAsync(CancellationToken.None);

        await connection.DeliverAsync("frigate/bench/audio/bark", "ON");

        var occurred = events.Should().ContainSingle().Subject;
        occurred.EventType.Should().Be(DeviceEventTypeTokens.CameraSoundDetected);
        occurred.Payload.SoundClass.Should().Be("bark");
        occurred.Payload.ObjectClass.Should().BeNull();
    }

    [Fact]
    public async Task Frigates_own_audio_switch_reaches_the_bridge()
    {
        var (connection, bridge, events) = AudioBridge();
        await bridge.StartAsync(CancellationToken.None);

        await connection.DeliverAsync("frigate/bench/audio/state", "OFF");

        bridge.Audio.Detection.Should().BeFalse();
        events.Should().BeEmpty("a switch changing is not a sound");
    }

    [Fact]
    public async Task Disposing_an_audio_bridge_takes_its_audio_subscription_with_it()
    {
        var (connection, bridge, _) = AudioBridge();
        await bridge.StartAsync(CancellationToken.None);

        await bridge.DisposeAsync();

        connection.SubscribedFilters.Should().BeEmpty();
    }
}
