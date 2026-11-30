using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Plugins.RtspCamera.Tests;

public class RtspCameraPluginEventSourceTests
{
    private static readonly Guid Instance = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid Provider = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid OtherProvider = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private const string ProviderTypeId = "frigate-events";

    private static string SourceId => $"camera-{Instance}";

    private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static Dictionary<string, string> Config() => new()
    {
        ["CameraName"] = "Terrace",
        ["StreamUrl"] = "rtsp://192.0.2.10:8554/c922",
    };

    private RtspCameraPlugin Plugin(IPluginHostServices host)
        => new(Instance, Config(), host)
        {
            ReconcileInterval = TimeSpan.FromMilliseconds(4),
            UtcNow = () => _now,
        };

    private static TestHost Host() => new();

    private static PeerCallContext Caller(Guid instanceId)
        => new(ProviderTypeId, instanceId);

    private static string Frame(
        string verb,
        string? sourceId = null,
        CameraEventSourceAttach? attach = null,
        CameraEventSourceState? state = null,
        CameraEventSourceEvent? occurred = null,
        int? protocolVersion = null)
        => CameraEventSourceContract.Write(new CameraEventSourceRequest(
            protocolVersion ?? CameraEventSourceContract.ProtocolVersion,
            verb,
            sourceId ?? SourceId,
            attach,
            state,
            occurred));

    private static CameraEventSourceAttach Declaration(int ttlSeconds = 90)
        => new(ProviderTypeId, ttlSeconds, Motion: true, MotionDetection: true);

    private static async Task<CameraEventSourceReply> CallAsync(
        RtspCameraPlugin plugin, string frame, Guid? from = null)
    {
        var reply = await plugin.HandlePeerCallAsync(
            Caller(from ?? Provider), frame, CancellationToken.None);

        return CameraEventSourceContract.ReadReply(reply)
            ?? throw new InvalidOperationException("the camera answered something that is not a reply");
    }

    private static Task<CameraEventSourceReply> AttachAsync(
        RtspCameraPlugin plugin, Guid? from = null, int ttlSeconds = 90)
        => CallAsync(plugin, Frame(CameraEventSourceContract.AttachVerb, attach: Declaration(ttlSeconds)), from);

    [Fact]
    public async Task A_payload_that_is_not_a_frame_is_refused_rather_than_thrown()
    {
        await using var plugin = Plugin(Host());
        await plugin.StartAsync(CancellationToken.None);

        var reply = await CallAsync(plugin, "{ this is not json");

        reply.Accepted.Should().BeFalse();
        reply.Reason.Should().NotBeNullOrWhiteSpace("a refusal the caller cannot read teaches it nothing");
    }

    [Fact]
    public async Task A_protocol_this_camera_cannot_read_is_refused_whole()
    {
        await using var plugin = Plugin(Host());
        await plugin.StartAsync(CancellationToken.None);

        var reply = await CallAsync(
            plugin,
            Frame(CameraEventSourceContract.AttachVerb, attach: Declaration(), protocolVersion: 99));

        reply.Accepted.Should().BeFalse();
        reply.Reason.Should().Contain("99", "a source has to learn which version it spoke");
    }

    [Fact]
    public async Task A_frame_addressed_to_a_different_camera_never_lands_on_this_one()
    {
        await using var plugin = Plugin(Host());
        await plugin.StartAsync(CancellationToken.None);

        var reply = await CallAsync(
            plugin,
            Frame(CameraEventSourceContract.AttachVerb, sourceId: "camera-somebody-else", attach: Declaration()));

        reply.Accepted.Should().BeFalse();
    }

    [Fact]
    public async Task A_verb_this_camera_does_not_know_is_refused()
    {
        await using var plugin = Plugin(Host());
        await plugin.StartAsync(CancellationToken.None);

        var reply = await CallAsync(plugin, Frame("delete"));

        reply.Accepted.Should().BeFalse();
    }

    [Fact]
    public async Task An_attach_that_says_nothing_about_what_it_reports_is_refused()
    {
        await using var plugin = Plugin(Host());
        await plugin.StartAsync(CancellationToken.None);

        var reply = await CallAsync(plugin, Frame(CameraEventSourceContract.AttachVerb));

        reply.Accepted.Should().BeFalse();
    }

    [Fact]
    public async Task A_second_source_is_refused_while_the_first_one_is_still_speaking()
    {
        await using var plugin = Plugin(Host());
        await plugin.StartAsync(CancellationToken.None);
        await AttachAsync(plugin);

        var reply = await AttachAsync(plugin, from: OtherProvider);

        reply.Accepted.Should().BeFalse(
            "two sources would take turns overwriting one camera's motion");
    }

    [Fact]
    public async Task A_state_frame_from_a_source_that_never_attached_is_refused()
    {
        await using var plugin = Plugin(Host());
        await plugin.StartAsync(CancellationToken.None);

        var reply = await CallAsync(
            plugin,
            Frame(CameraEventSourceContract.StateVerb, state: new CameraEventSourceState(Motion: true)));

        reply.Accepted.Should().BeFalse();
        reply.Attached.Should().BeFalse();
    }

    [Fact]
    public async Task One_plugin_instance_cannot_report_on_anothers_attachment()
    {
        await using var plugin = Plugin(Host());
        await plugin.StartAsync(CancellationToken.None);
        await AttachAsync(plugin);

        var reply = await CallAsync(
            plugin,
            Frame(CameraEventSourceContract.StateVerb, state: new CameraEventSourceState(Motion: true)),
            from: OtherProvider);

        reply.Accepted.Should().BeFalse("the caller's identity comes from the host, not from the frame");
    }

    [Fact]
    public async Task An_event_a_camera_cannot_mean_is_refused()
    {
        var host = Host();
        await using var plugin = Plugin(host);
        await plugin.StartAsync(CancellationToken.None);
        await AttachAsync(plugin);

        var reply = await CallAsync(plugin, Frame(
            CameraEventSourceContract.EventVerb,
            occurred: new CameraEventSourceEvent(DeviceEventTypeTokens.ButtonSingleClick, DateTimeOffset.UtcNow)));

        reply.Accepted.Should().BeFalse();
        host.Events.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task An_event_type_nobody_declared_is_refused_too()
    {
        var host = Host();
        await using var plugin = Plugin(host);
        await plugin.StartAsync(CancellationToken.None);
        await AttachAsync(plugin);

        var reply = await CallAsync(plugin, Frame(
            CameraEventSourceContract.EventVerb,
            occurred: new CameraEventSourceEvent("camera.ghostSeen", DateTimeOffset.UtcNow)));

        reply.Accepted.Should().BeFalse();
        host.Events.Events.Should().BeEmpty("a source cannot invent a vocabulary for somebody else's device");
    }

    [Fact]
    public async Task A_camera_with_no_source_offers_no_control_nothing_can_answer()
    {
        var host = Host();
        await using var plugin = Plugin(host);
        await plugin.StartAsync(CancellationToken.None);

        host.DeviceEventSink.Discovered.Should().ContainSingle()
            .Which.Should().BeOfType<DiscoveredCameraDevice>()
            .Which.Motion.Should().BeNull();
        plugin.SupportsTypedCommands.Should().BeFalse();
    }

    [Fact]
    public async Task Attaching_re_declares_the_camera_with_the_traits_the_source_offered()
    {
        var host = Host();
        await using var plugin = Plugin(host);
        await plugin.StartAsync(CancellationToken.None);

        var reply = await AttachAsync(plugin);

        reply.Accepted.Should().BeTrue();
        reply.Attached.Should().BeTrue();
        reply.CameraName.Should().Be("Terrace", "the source has nothing else to name this camera by");

        var discovered = host.DeviceEventSink.Discovered.Last().Should().BeOfType<DiscoveredCameraDevice>().Subject;
        discovered.Motion.Should().NotBeNull();
        discovered.MotionDetection.Should().NotBeNull();
    }

    [Fact]
    public async Task Motion_and_online_go_out_together_in_every_snapshot()
    {
        var host = Host();
        await using var plugin = Plugin(host);
        await plugin.StartAsync(CancellationToken.None);
        await AttachAsync(plugin);

        await CallAsync(plugin, Frame(
            CameraEventSourceContract.StateVerb,
            state: new CameraEventSourceState(Motion: true, MotionDetection: true)));

        var camera = host.DeviceEventSink.CanonicalStateChanges.Last().State
            .Should().BeOfType<CameraDevice>().Subject;
        camera.Motion.Should().BeTrue();
        camera.Online.Should().BeTrue(
            "the backend replaces the snapshot wholesale, so a motion-only push would erase the camera's half");
    }

    [Fact]
    public async Task A_detection_reaches_the_backend_as_this_cameras_own_event()
    {
        var host = Host();
        await using var plugin = Plugin(host);
        await plugin.StartAsync(CancellationToken.None);
        await AttachAsync(plugin);

        var reply = await CallAsync(plugin, Frame(
            CameraEventSourceContract.EventVerb,
            occurred: new CameraEventSourceEvent(
                DeviceEventTypeTokens.CameraObjectDetected,
                new DateTimeOffset(2026, 1, 1, 11, 59, 0, TimeSpan.Zero),
                ObjectClass: "person",
                Zone: "driveway",
                Confidence: 0.87)));

        reply.Accepted.Should().BeTrue();
        var occurred = host.Events.Events.Should().ContainSingle().Subject;
        occurred.EventType.Should().Be(DeviceEventTypeTokens.CameraObjectDetected);
        occurred.Payload.ObjectClass.Should().Be("person");
        occurred.Payload.Zone.Should().Be("driveway");
        occurred.Payload.Confidence.Should().Be(0.87);
    }

    [Fact]
    public async Task What_a_camera_heard_reaches_the_backend()
    {
        var host = Host();
        await using var plugin = Plugin(host);
        await plugin.StartAsync(CancellationToken.None);
        await AttachAsync(plugin);

        await CallAsync(plugin, Frame(
            CameraEventSourceContract.EventVerb,
            occurred: new CameraEventSourceEvent(
                "camera.soundDetected", DateTimeOffset.UtcNow, SoundClass: "crying")));

        host.Events.Events.Select(e => e.Payload.SoundClass).Should().Contain("crying");
    }

    [Fact]
    public async Task Speech_transcription_is_no_longer_a_thing_a_camera_can_report()
    {
        var host = Host();
        await using var plugin = Plugin(host);
        await plugin.StartAsync(CancellationToken.None);
        await AttachAsync(plugin);

        var reply = await CallAsync(plugin, Frame(
            CameraEventSourceContract.EventVerb,
            occurred: new CameraEventSourceEvent(
                "camera.speechTranscribed", DateTimeOffset.UtcNow, SoundClass: "speech")));

        reply.Accepted.Should().BeFalse();
        host.Events.Events.Should().BeEmpty("a refused event must not reach the backend by another door");
    }

    [Fact]
    public async Task A_source_that_stops_speaking_stops_being_believed()
    {
        var host = Host();
        await using var plugin = Plugin(host);
        await plugin.StartAsync(CancellationToken.None);
        await AttachAsync(plugin, ttlSeconds: 30);
        await CallAsync(plugin, Frame(
            CameraEventSourceContract.StateVerb, state: new CameraEventSourceState(Motion: true)));

        _now += TimeSpan.FromMinutes(1);
        await plugin.TriggerResyncAsync(CancellationToken.None);

        host.DeviceEventSink.CanonicalStateChanges.Last().State
            .Should().BeOfType<CameraDevice>()
            .Which.Motion.Should().BeNull("a motion reading nobody is refreshing is worse than none");
    }

    [Fact]
    public async Task A_dead_sources_traits_come_off_the_device_with_nobody_asking()
    {
        var host = Host();
        await using var plugin = Plugin(host);
        await plugin.StartAsync(CancellationToken.None);
        await AttachAsync(plugin, ttlSeconds: 30);
        host.DeviceEventSink.Discovered.Last().Should().BeOfType<DiscoveredCameraDevice>()
            .Which.Motion.Should().NotBeNull("the source declared it, so the device offers it");

        _now += TimeSpan.FromMinutes(1);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline
            && host.DeviceEventSink.Discovered.Last() is DiscoveredCameraDevice { Motion: not null })
        {
            await Task.Delay(5);
        }

        host.DeviceEventSink.Discovered.Last().Should().BeOfType<DiscoveredCameraDevice>()
            .Which.Motion.Should().BeNull("a trait nobody is refreshing must stop being declared");
    }

    [Fact]
    public async Task A_ttl_no_camera_would_agree_to_is_cut_down_to_one_it_would()
    {
        await using var plugin = Plugin(Host());
        await plugin.StartAsync(CancellationToken.None);
        await AttachAsync(plugin, ttlSeconds: (int)TimeSpan.FromDays(30).TotalSeconds);

        _now += RtspCameraPlugin.MaxEventSourceTtl + TimeSpan.FromMinutes(1);
        var reply = await CallAsync(plugin, Frame(
            CameraEventSourceContract.StateVerb, state: new CameraEventSourceState(Motion: true)));

        reply.Accepted.Should().BeFalse("a source's own number is not something to take on trust");
    }

    [Fact]
    public async Task Speaking_keeps_a_source_believed_for_another_ttl()
    {
        await using var plugin = Plugin(Host());
        await plugin.StartAsync(CancellationToken.None);
        await AttachAsync(plugin, ttlSeconds: 30);

        for (var beat = 0; beat < 5; beat++)
        {
            _now += TimeSpan.FromSeconds(20);
            var beaten = await CallAsync(plugin, Frame(CameraEventSourceContract.HeartbeatVerb));
            beaten.Attached.Should().BeTrue();
        }
    }

    [Fact]
    public async Task A_heartbeat_from_a_source_this_camera_forgot_says_so_instead_of_failing()
    {
        await using var plugin = Plugin(Host());
        await plugin.StartAsync(CancellationToken.None);

        var reply = await CallAsync(plugin, Frame(CameraEventSourceContract.HeartbeatVerb));

        reply.Accepted.Should().BeTrue();
        reply.Attached.Should().BeFalse("that answer is the only way a source learns to attach again");
    }

    [Fact]
    public async Task Re_attaching_keeps_what_the_source_already_reported()
    {
        var host = Host();
        await using var plugin = Plugin(host);
        await plugin.StartAsync(CancellationToken.None);
        await AttachAsync(plugin);
        await CallAsync(plugin, Frame(
            CameraEventSourceContract.StateVerb, state: new CameraEventSourceState(Motion: true)));

        await AttachAsync(plugin);

        host.DeviceEventSink.CanonicalStateChanges.Last().State
            .Should().BeOfType<CameraDevice>()
            .Which.Motion.Should().BeTrue("blanking motion until the next broker message would flap the camera");
    }

    [Fact]
    public async Task Detaching_takes_the_traits_off_the_camera_and_frees_it_for_another_source()
    {
        var host = Host();
        await using var plugin = Plugin(host);
        await plugin.StartAsync(CancellationToken.None);
        await AttachAsync(plugin);

        var detached = await CallAsync(plugin, Frame(CameraEventSourceContract.DetachVerb));

        detached.Attached.Should().BeFalse();
        host.DeviceEventSink.Discovered.Last().Should().BeOfType<DiscoveredCameraDevice>()
            .Which.Motion.Should().BeNull();
        (await AttachAsync(plugin, from: OtherProvider)).Accepted.Should().BeTrue();
    }

    [Fact]
    public async Task A_detach_from_somebody_else_leaves_the_attachment_alone()
    {
        await using var plugin = Plugin(Host());
        await plugin.StartAsync(CancellationToken.None);
        await AttachAsync(plugin);

        await CallAsync(plugin, Frame(CameraEventSourceContract.DetachVerb), from: OtherProvider);

        var beat = await CallAsync(plugin, Frame(CameraEventSourceContract.HeartbeatVerb));
        beat.Attached.Should().BeTrue();
    }

    [Fact]
    public async Task Stopping_this_camera_leaves_no_attachment_for_the_next_start()
    {
        var host = Host();
        var plugin = Plugin(host);
        await plugin.StartAsync(CancellationToken.None);
        await AttachAsync(plugin);
        await plugin.StopAsync(CancellationToken.None);

        await plugin.StartAsync(CancellationToken.None);

        host.DeviceEventSink.Discovered.Last().Should().BeOfType<DiscoveredCameraDevice>()
            .Which.Motion.Should().BeNull("a configuration edit restarts the plugin, and no state survives one");
        (await CallAsync(plugin, Frame(CameraEventSourceContract.HeartbeatVerb))).Attached.Should().BeFalse();
    }
}
