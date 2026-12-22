using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.FrigateEvents.Frigate;
using Reeve.Plugins.FrigateEvents.Frigate.Tests;
using Reeve.Plugins.Shared.Mqtt;
using Xunit;

namespace Reeve.Plugins.FrigateEvents.Tests;

public class FrigateListeningReportingTests
{
    private const string Level = "frigate/nursery/audio/dBFS";
    private const string Crying = "frigate/nursery/audio/crying";
    private const string Bark = "frigate/nursery/audio/bark";
    private const string Available = "frigate/available";

    private readonly FakeMqttConnection _connection = new();
    private readonly ManualTimeProvider _clock = new();
    private readonly List<string?> _heard = [];

    private async Task<FrigateMqttBridge> StartedAsync()
    {
        var bridge = new FrigateMqttBridge(
            _connection, new FrigateTopics("frigate", "nursery"), RecordAsync,
            new FrigateAudioOptions(SoundDetection: true), clock: _clock);
        await bridge.StartAsync(CancellationToken.None);
        return bridge;
    }

    private Task RecordAsync(DeviceEventOccurredEvent occurred, DateTimeOffset? frameTimeUtc)
    {
        if (occurred.EventType == DeviceEventTypeTokens.CameraListening) _heard.Add(occurred.Payload.SoundClass);
        return Task.CompletedTask;
    }

    private async Task NextReportAsync()
    {
        _clock.Advance(CameraListeningReporting.RepeatEvery);
        await _connection.DeliverAsync(Level, "-41.5");
    }

    [Fact]
    public async Task Arriving_audio_is_reported_once_per_repeat_interval()
    {
        await using var bridge = await StartedAsync();

        await _connection.DeliverAsync(Level, "-41.5");
        _clock.Advance(CameraListeningReporting.RepeatEvery / 2);
        await _connection.DeliverAsync(Level, "-41.5");
        _heard.Should().Equal([null]);

        _clock.Advance(CameraListeningReporting.RepeatEvery / 2);
        await _connection.DeliverAsync(Level, "-41.5");
        _heard.Should().Equal([null, null]);
    }

    [Fact]
    public async Task Without_arriving_audio_nothing_is_reported_even_while_a_sound_is_on()
    {
        await using var bridge = await StartedAsync();

        await _connection.DeliverAsync("frigate/nursery/audio/state", "ON");
        await _connection.DeliverAsync(Crying, "ON");
        _clock.Advance(CameraListeningReporting.StaleAfter);

        _heard.Should().BeEmpty();
    }

    [Fact]
    public async Task Every_sound_that_is_going_on_gets_its_own_report_until_it_ends()
    {
        await using var bridge = await StartedAsync();
        await _connection.DeliverAsync(Crying, "ON");
        await _connection.DeliverAsync(Bark, "ON");

        await NextReportAsync();
        _heard.Should().BeEquivalentTo(["crying", "bark"]);

        _heard.Clear();
        await _connection.DeliverAsync(Bark, "OFF");
        await NextReportAsync();
        _heard.Should().Equal(["crying"]);

        _heard.Clear();
        await _connection.DeliverAsync(Crying, "OFF");
        await NextReportAsync();
        _heard.Should().Equal([null]);
    }

    [Fact]
    public async Task A_sound_whose_end_may_have_been_lost_in_a_reconnect_is_not_repeated()
    {
        await using var bridge = await StartedAsync();
        await _connection.DeliverAsync(Available, "online", retained: true);
        await _connection.DeliverAsync(Crying, "ON");

        await _connection.DeliverAsync(Available, "online", retained: true);
        await NextReportAsync();

        _heard.Should().Equal([null]);
    }

    [Fact]
    public async Task The_plugin_reports_listening_onto_its_camera()
    {
        var cameraId = Guid.NewGuid();
        var mqtt = new FakeMqttAccess();
        var events = new FakeEvents();
        var host = new FakePluginHostServices();
        host.With<IMqttBroker>(mqtt);
        host.With<IDeviceReadAccess>(FakeDevices.WithCamera());
        host.With<IDeviceEventContribution>(events);
        var config = new Dictionary<string, string>
        {
            ["CameraDeviceId"] = cameraId.ToString(),
            ["MqttHost"] = "192.0.2.30",
            ["FrigateCameraName"] = "nursery",
            ["SoundDetection"] = "true",
        };
        await using var plugin = new FrigateEventsPlugin(Guid.NewGuid(), config, host, _clock);
        await plugin.StartAsync(CancellationToken.None);

        await mqtt.Connection.DeliverAsync(Level, "-41.5");

        events.Reported.Should().ContainSingle(r =>
            r.DeviceId == cameraId && r.Event.EventType == DeviceEventTypeTokens.CameraListening);
    }
}
