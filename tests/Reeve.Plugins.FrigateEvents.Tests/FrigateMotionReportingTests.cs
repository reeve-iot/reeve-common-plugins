using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.FrigateEvents.Mqtt;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.FrigateEvents.Frigate;
using Reeve.Plugins.FrigateEvents.Frigate.Tests;
using Xunit;

namespace Reeve.Plugins.FrigateEvents.Tests;

public class FrigateMotionReportingTests
{
    private static readonly Guid CameraId = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
    private const string Motion = "frigate/terrace/motion";
    private const string Activity = "frigate/camera_activity";
    private const string Moving = "{\"terrace\":{\"motion\":true}}";
    private const string Still = "{\"terrace\":{\"motion\":false}}";

    private static Dictionary<string, string> Config(bool enabled = true)
        => new() { ["CameraDeviceId"] = CameraId.ToString(), ["MqttHost"] = "192.0.2.30",
            ["FrigateCameraName"] = "terrace", ["ReportMotion"] = enabled ? "true" : "false" };

    private static int Beats(FakeEvents events) => events.Count(DeviceEventTypeTokens.CameraMotionDetected);

    private static int Requests(FakeMqttConnection conn) => conn.Published.Count(p => p.Topic == "frigate/onConnect");

    private sealed record Rig(
        FrigateEventsPlugin Plugin, FakeMqttConnection Conn, FakeEvents Events, ManualTimeProvider Clock,
        FakeSwitchOwnership? Ownership);

    private static async Task<Rig> StartedAsync(
        Dictionary<string, string>? config = null, bool lease = false, FakeEvents? events = null)
    {
        var mqtt = new FakeMqttAccess();
        events ??= new FakeEvents();
        var host = Host(events, mqtt);
        FakeSwitchOwnership? ownership = null;
        if (lease)
        {
            ownership = new FakeSwitchOwnership();
            host.With<IPluginConnectionOwnership>(ownership);
        }

        var clock = new ManualTimeProvider();
        var plugin = new FrigateEventsPlugin(Guid.NewGuid(), config ?? Config(), host, clock);
        await plugin.StartAsync(CancellationToken.None);
        return new Rig(plugin, mqtt.Connection, events, clock, ownership);
    }

    private static void Run(Rig rig, TimeSpan span)
    {
        for (var elapsed = TimeSpan.Zero; elapsed < span; elapsed += CameraMotionReporting.RepeatEvery)
            rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
    }

    [Fact]
    public async Task Motion_starts_immediately_repeats_and_stops_on_off()
    {
        var rig = await StartedAsync();
        await using var plugin = rig.Plugin;

        await rig.Conn.DeliverAsync(Motion, "ON");
        Beats(rig.Events).Should().Be(1);
        await rig.Conn.DeliverAsync(Motion, "ON");
        Beats(rig.Events).Should().Be(1);
        rig.Clock.Advance(TimeSpan.FromTicks(CameraMotionReporting.RepeatEvery.Ticks * 3));
        Beats(rig.Events).Should().Be(4);
        await rig.Conn.DeliverAsync(Motion, "OFF");
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
        Beats(rig.Events).Should().Be(4);
        await rig.Conn.DeliverAsync(Motion, "ON");
        Beats(rig.Events).Should().Be(5);
        await rig.Conn.DeliverAsync("frigate/terrace/motion/state", "OFF");
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
        Beats(rig.Events).Should().Be(5);
    }

    [Theory]
    [InlineData("frigate/available", "offline")]
    [InlineData("frigate/available", "stopped")]
    [InlineData("frigate/available", "")]
    [InlineData("frigate/terrace/enabled/state", "OFF")]
    public async Task Each_end_signal_stops_a_running_heartbeat(string topic, string payload)
    {
        var rig = await StartedAsync();
        await using var plugin = rig.Plugin;
        await rig.Conn.DeliverAsync(Motion, "ON");

        await rig.Conn.DeliverAsync(topic, payload);
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);

        Beats(rig.Events).Should().Be(1);
    }

    [Theory]
    [InlineData("frigate/terrace/enabled/state", "ON")]
    [InlineData("frigate/other/enabled/state", "OFF")]
    [InlineData("frigate/terrace/detect/state", "OFF")]
    public async Task Signals_that_do_not_end_motion_leave_the_heartbeat_running(string topic, string payload)
    {
        var rig = await StartedAsync();
        await using var plugin = rig.Plugin;
        await rig.Conn.DeliverAsync(Motion, "ON");

        await rig.Conn.DeliverAsync(topic, payload);
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);

        Beats(rig.Events).Should().Be(2);
    }

    [Fact]
    public async Task A_stopped_frigate_shows_on_the_health_report_too()
    {
        var rig = await StartedAsync();
        await using var plugin = rig.Plugin;
        await rig.Conn.DeliverAsync("frigate/available", "stopped");

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
    }

    [Fact]
    public async Task The_broker_link_down_at_a_tick_stops_the_heartbeat()
    {
        var rig = await StartedAsync();
        await using var plugin = rig.Plugin;
        await rig.Conn.DeliverAsync(Motion, "ON");

        rig.Conn.Disconnect();
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
        await rig.Conn.ConnectAsync(CancellationToken.None);
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);

        Beats(rig.Events).Should().Be(1);
    }

    [Fact]
    public async Task Stopping_the_plugin_ends_the_heartbeat_even_if_the_link_still_looks_up()
    {
        var rig = await StartedAsync();
        rig.Conn.StaysConnectedAfterDispose = true;
        await rig.Conn.DeliverAsync(Motion, "ON");

        await rig.Plugin.StopAsync(CancellationToken.None);
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);

        Beats(rig.Events).Should().Be(1);
        await rig.Plugin.DisposeAsync();
    }

    [Fact]
    public async Task Disposing_the_bridge_ends_its_heartbeat_whatever_the_plugin_does_next()
    {
        var clock = new ManualTimeProvider();
        var conn = new FakeMqttConnection { StaysConnectedAfterDispose = true };
        var sent = 0;
        var bridge = new FrigateMqttBridge(conn, new FrigateTopics("frigate", "terrace"),
            (_, _) => { sent++; return Task.CompletedTask; }, reportMotion: true, clock: clock);
        await bridge.StartAsync(CancellationToken.None);
        await conn.DeliverAsync(Motion, "ON");
        sent.Should().Be(1);

        await bridge.DisposeAsync();
        clock.Advance(CameraMotionReporting.RepeatEvery);

        sent.Should().Be(1);
    }

    [Fact]
    public async Task A_garbled_motion_payload_does_not_revive_a_heartbeat_that_offline_stopped()
    {
        var rig = await StartedAsync();
        await using var plugin = rig.Plugin;
        await rig.Conn.DeliverAsync(Motion, "ON");
        await rig.Conn.DeliverAsync("frigate/available", "offline");
        await rig.Conn.DeliverAsync(Motion, "garbage");
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);

        Beats(rig.Events).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disabled_motion_neither_subscribes_nor_reports(bool configured)
    {
        var mqtt = new FakeMqttAccess();
        var events = new FakeEvents();
        await using var plugin = new FrigateEventsPlugin(Guid.NewGuid(), Config(configured), Host(events, mqtt));
        await plugin.StartAsync(CancellationToken.None);
        await mqtt.Connection.DeliverAsync(Motion, "ON");
        Beats(events).Should().Be(configured ? 1 : 0);
        mqtt.Connection.SubscribedFilters.Contains("frigate/camera_activity").Should().Be(configured);
        mqtt.Connection.SubscribedFilters.Contains("frigate/terrace/enabled/state").Should().Be(configured);
    }

    [Fact]
    public async Task Host_refusal_degrades_health_and_a_later_acceptance_clears_it()
    {
        var events = new FakeEvents { Accepts = false };
        var rig = await StartedAsync(events: events);
        await using var plugin = rig.Plugin;
        Requests(rig.Conn).Should().Be(1);
        await rig.Conn.DeliverAsync(Motion, "ON");
        var refused = plugin.GetHealth();
        refused.Status.Should().Be(PluginHealthStatus.Degraded);
        refused.Message.Should().Contain("motion heartbeat");

        events.Accepts = true;
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);

        Beats(events).Should().Be(1);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_throwing_host_call_does_not_kill_the_repeat_or_a_false_seed_stop_motion()
    {
        var rig = await StartedAsync(events: new FakeEvents { ThrowOnce = true });
        await using var plugin = rig.Plugin;
        await rig.Conn.DeliverAsync(Motion, "ON");
        Beats(rig.Events).Should().Be(0);
        await rig.Conn.DeliverAsync(Activity, Still);
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
        Beats(rig.Events).Should().Be(1);
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
        Beats(rig.Events).Should().Be(2);
    }

    [Fact]
    public async Task A_later_tick_that_fails_does_not_end_the_stretch()
    {
        var rig = await StartedAsync(events: new FakeEvents { ThrowOnCall = 3 });
        await using var plugin = rig.Plugin;
        await rig.Conn.DeliverAsync(Motion, "ON");
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
        Beats(rig.Events).Should().Be(2);

        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);

        Beats(rig.Events).Should().Be(4);
    }

    [Fact]
    public async Task A_cancelled_first_beat_neither_escapes_into_the_broker_handler_nor_ends_the_stretch()
    {
        var events = new FakeEvents { ThrowOnCall = 1, Failure = new OperationCanceledException() };
        var rig = await StartedAsync(events: events);
        await using var plugin = rig.Plugin;

        await rig.Conn.DeliverAsync(Motion, "ON");
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);

        Beats(events).Should().Be(1);
    }

    [Fact]
    public async Task Peer_lease_blocks_motion_until_takeover_then_requests_a_seed()
    {
        var rig = await StartedAsync(lease: true);
        await using var plugin = rig.Plugin;
        rig.Ownership!.PeerHolds = true;
        var fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "frigate-camera-activity-0.18.2.json"));
        await rig.Conn.DeliverAsync(Activity, fixture);
        Beats(rig.Events).Should().Be(0);
        await rig.Conn.DeliverAsync(Motion, "ON");
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
        Beats(rig.Events).Should().Be(0);
        var before = Requests(rig.Conn);

        rig.Ownership.PeerHolds = false;
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);

        Beats(rig.Events).Should().Be(1);
        Requests(rig.Conn).Should().Be(before + 1);
    }

    [Fact]
    public async Task A_takeover_starts_from_the_seed_alone_when_no_ON_ever_reached_this_replica()
    {
        var rig = await StartedAsync(lease: true);
        await using var plugin = rig.Plugin;
        rig.Ownership!.PeerHolds = true;
        var fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "frigate-camera-activity-0.18.2.json"));
        await rig.Conn.DeliverAsync(Activity, fixture);

        rig.Ownership.PeerHolds = false;
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);

        Beats(rig.Events).Should().Be(1);
    }

    [Fact]
    public async Task The_seed_alone_starts_the_heartbeat_for_this_camera_and_no_other()
    {
        var rig = await StartedAsync();
        await using var plugin = rig.Plugin;

        await rig.Conn.DeliverAsync(Activity, "{\"garage\":{\"motion\":true},\"terrace\":{\"motion\":false}}");
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
        Beats(rig.Events).Should().Be(0);

        var fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "frigate-camera-activity-0.18.2.json"));
        await rig.Conn.DeliverAsync(Activity, fixture);
        Beats(rig.Events).Should().Be(1);
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
        Beats(rig.Events).Should().Be(2);
    }

    [Fact]
    public async Task One_request_goes_out_at_start_however_many_messages_follow()
    {
        var rig = await StartedAsync();
        await using var plugin = rig.Plugin;

        foreach (var (topic, payload) in new[]
        {
            ("frigate/available", "online"), ("frigate/terrace/motion/state", "ON"), ("frigate/terrace/enabled/state", "ON"),
            ("frigate/terrace/detect/state", "ON"), (Activity, Still), (Motion, "OFF"),
        })
        {
            await rig.Conn.DeliverAsync(topic, payload, retained: true);
        }

        Requests(rig.Conn).Should().Be(1);
    }

    [Fact]
    public async Task A_request_that_failed_is_repeated_by_the_next_message_and_then_not_again()
    {
        var mqtt = new FakeMqttAccess();
        mqtt.Connection.PublishFault = new IOException("link not up yet");
        await using var plugin = new FrigateEventsPlugin(Guid.NewGuid(), Config(), Host(new FakeEvents(), mqtt));
        await plugin.StartAsync(CancellationToken.None);
        mqtt.Connection.RefusedPublishes.Should().Be(1);
        mqtt.Connection.PublishFault = null;

        await mqtt.Connection.DeliverAsync("frigate/available", "online");
        await mqtt.Connection.DeliverAsync("frigate/terrace/motion/state", "ON");

        Requests(mqtt.Connection).Should().Be(1);
    }

    [Fact]
    public async Task Lease_loss_suppresses_ticks_and_reacquisition_resumes_them()
    {
        var rig = await StartedAsync(lease: true);
        await using var plugin = rig.Plugin;
        await rig.Conn.DeliverAsync(Motion, "ON");
        Beats(rig.Events).Should().Be(1);

        rig.Ownership!.LeaseLost = true;
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
        Beats(rig.Events).Should().Be(1);

        rig.Ownership.LeaseLost = false;
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
        Beats(rig.Events).Should().Be(2);
    }

    [Fact]
    public async Task Missing_report_motion_switch_does_not_subscribe_or_report()
    {
        var mqtt = new FakeMqttAccess();
        var events = new FakeEvents();
        var config = Config();
        config.Remove("ReportMotion");
        await using var plugin = new FrigateEventsPlugin(Guid.NewGuid(), config, Host(events, mqtt));
        await plugin.StartAsync(CancellationToken.None);
        await mqtt.Connection.DeliverAsync(Motion, "ON");
        Beats(events).Should().Be(0);
        mqtt.Connection.SubscribedFilters.Should().NotContain("frigate/camera_activity");
    }

    private static async Task ReconnectAsync(Rig rig)
        => await rig.Conn.DeliverAsync("frigate/available", "online", retained: true);

    private static async Task<Rig> MovingAsync()
    {
        var rig = await StartedAsync();
        await rig.Conn.DeliverAsync("frigate/available", "online", retained: true);
        await rig.Conn.DeliverAsync(Motion, "ON");
        return rig;
    }

    [Fact]
    public async Task A_reconnect_between_ticks_ends_the_heartbeat_at_once_and_asks_frigate()
    {
        var rig = await MovingAsync();
        await using var plugin = rig.Plugin;
        var before = Requests(rig.Conn);

        rig.Conn.Disconnect();
        await rig.Conn.ConnectAsync(CancellationToken.None);
        await ReconnectAsync(rig);

        Requests(rig.Conn).Should().Be(before + 1);
        Run(rig, TimeSpan.FromSeconds(2));
        Beats(rig.Events).Should().Be(1, "the OFF may have been lost, and nothing says the motion is still going");
    }

    [Fact]
    public async Task A_positive_answer_after_a_reconnect_restarts_the_heartbeat()
    {
        var rig = await MovingAsync();
        await using var plugin = rig.Plugin;
        await ReconnectAsync(rig);

        await rig.Conn.DeliverAsync(Activity, Moving);
        Beats(rig.Events).Should().Be(2);
        Run(rig, TimeSpan.FromSeconds(4));

        Beats(rig.Events).Should().Be(4);
    }

    [Fact]
    public async Task A_frigate_ON_after_a_reconnect_restarts_the_heartbeat()
    {
        var rig = await MovingAsync();
        await using var plugin = rig.Plugin;
        await ReconnectAsync(rig);
        Run(rig, TimeSpan.FromSeconds(2));
        Beats(rig.Events).Should().Be(1);

        await rig.Conn.DeliverAsync(Motion, "ON");
        Run(rig, TimeSpan.FromSeconds(2));

        Beats(rig.Events).Should().Be(3);
    }

    [Fact]
    public async Task Still_answers_after_a_reconnect_neither_start_nor_stop_anything()
    {
        var rig = await MovingAsync();
        await using var plugin = rig.Plugin;
        await ReconnectAsync(rig);

        for (var i = 0; i < 3; i++)
        {
            await rig.Conn.DeliverAsync(Activity, Still);
            Run(rig, TimeSpan.FromSeconds(4));
        }

        Beats(rig.Events).Should().Be(1, "a still frame does not start motion");

        await rig.Conn.DeliverAsync(Motion, "ON");
        await rig.Conn.DeliverAsync(Activity, Still);
        Run(rig, TimeSpan.FromSeconds(4));
        Beats(rig.Events).Should().Be(4, "and a still frame does not end a stretch Frigate started either");
    }

    [Fact]
    public async Task A_reconnect_is_asked_about_three_times_at_most_and_the_next_one_gets_three_more()
    {
        var rig = await MovingAsync();
        await using var plugin = rig.Plugin;
        var before = Requests(rig.Conn);

        await ReconnectAsync(rig);
        for (var i = 0; i < 30; i++)
        {
            Run(rig, TimeSpan.FromSeconds(2));
            await rig.Conn.DeliverAsync("frigate/terrace/motion/state", "ON", retained: true);
        }

        Requests(rig.Conn).Should().Be(before + 3);
        var spread = Requests(rig.Conn);

        await ReconnectAsync(rig);
        Run(rig, TimeSpan.FromMinutes(1));

        Requests(rig.Conn).Should().Be(spread + 3);
    }

    [Fact]
    public async Task The_asks_after_a_reconnect_are_spread_over_about_ten_seconds()
    {
        var rig = await MovingAsync();
        await using var plugin = rig.Plugin;
        var before = Requests(rig.Conn);

        await ReconnectAsync(rig);
        Requests(rig.Conn).Should().Be(before + 1);
        Run(rig, TimeSpan.FromSeconds(2));
        Requests(rig.Conn).Should().Be(before + 1);
        Run(rig, TimeSpan.FromSeconds(10));

        Requests(rig.Conn).Should().Be(before + 3);
    }

    [Fact]
    public async Task An_ask_timer_callback_already_queued_when_the_asks_ran_out_asks_nothing()
    {
        var rig = await MovingAsync();
        await using var plugin = rig.Plugin;
        await ReconnectAsync(rig);
        Run(rig, TimeSpan.FromMinutes(1));
        var asked = Requests(rig.Conn);

        rig.Clock.FireQueuedCallbacks();

        Requests(rig.Conn).Should().Be(asked);
    }

    [Fact]
    public async Task A_late_positive_answer_to_a_follow_up_ask_restarts_the_heartbeat()
    {
        var rig = await MovingAsync();
        await using var plugin = rig.Plugin;
        await ReconnectAsync(rig);
        await rig.Conn.DeliverAsync(Activity, Still);
        Run(rig, TimeSpan.FromSeconds(4));
        await rig.Conn.DeliverAsync(Activity, Still);
        Run(rig, TimeSpan.FromSeconds(4));
        Beats(rig.Events).Should().Be(1);

        await rig.Conn.DeliverAsync(Activity, Moving);

        Beats(rig.Events).Should().Be(2);
    }

    [Fact]
    public async Task A_frigate_that_restarts_while_the_heartbeat_runs_is_asked_what_it_sees()
    {
        var rig = await StartedAsync();
        await using var plugin = rig.Plugin;
        await rig.Conn.DeliverAsync("frigate/available", "online");
        await rig.Conn.DeliverAsync(Motion, "ON");

        await rig.Conn.DeliverAsync("frigate/available", "stopped");
        await rig.Conn.DeliverAsync("frigate/available", "online");
        await rig.Conn.DeliverAsync(Activity, "{\"terrace\":{\"config\":{\"enabled\":true}}}");
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);

        Beats(rig.Events).Should().Be(1);
        Requests(rig.Conn).Should().Be(2);
    }

    [Fact]
    public async Task After_a_link_loss_the_first_message_back_ends_the_session_and_asks_frigate()
    {
        var rig = await StartedAsync();
        await using var plugin = rig.Plugin;
        await rig.Conn.DeliverAsync(Motion, "ON");
        rig.Conn.Disconnect();
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
        await rig.Conn.ConnectAsync(CancellationToken.None);
        var before = Requests(rig.Conn);

        await rig.Conn.DeliverAsync("frigate/terrace/motion/state", "ON", retained: true);
        Requests(rig.Conn).Should().Be(before + 1);
        Beats(rig.Events).Should().Be(1);
        await rig.Conn.DeliverAsync(Activity, Moving);

        Beats(rig.Events).Should().Be(2);
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
        Beats(rig.Events).Should().Be(3);
    }

    [Fact]
    public async Task A_still_camera_in_an_unasked_camera_activity_does_not_end_a_running_heartbeat()
    {
        var rig = await StartedAsync();
        await using var plugin = rig.Plugin;
        await rig.Conn.DeliverAsync(Motion, "ON");

        await rig.Conn.DeliverAsync(Activity, Still);
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);

        Beats(rig.Events).Should().Be(2);
    }

    [Fact]
    public async Task Re_enabling_a_camera_that_was_disabled_asks_frigate_for_motion_already_under_way()
    {
        var rig = await StartedAsync();
        await using var plugin = rig.Plugin;
        await rig.Conn.DeliverAsync(Motion, "ON");
        await rig.Conn.DeliverAsync("frigate/terrace/enabled/state", "OFF");
        var before = Requests(rig.Conn);

        await rig.Conn.DeliverAsync("frigate/terrace/enabled/state", "ON");
        Requests(rig.Conn).Should().Be(before + 1);
        await rig.Conn.DeliverAsync(Activity, Moving);
        await rig.Conn.DeliverAsync("frigate/terrace/enabled/state", "ON");

        Beats(rig.Events).Should().Be(2);
        Requests(rig.Conn).Should().Be(before + 1, "only a camera that was seen disabled needs the question");
    }

    [Fact]
    public async Task Motion_without_a_reconnect_keeps_beating_for_hours_and_asks_nothing()
    {
        var rig = await StartedAsync();
        await using var plugin = rig.Plugin;
        await rig.Conn.DeliverAsync(Motion, "ON");
        var asks = Requests(rig.Conn);

        for (var hour = 1; hour <= 2; hour++)
        {
            Run(rig, TimeSpan.FromHours(1));
            Beats(rig.Events).Should().Be(1 + 1800 * hour);
            Requests(rig.Conn).Should().Be(asks);
        }
    }

    [Fact]
    public async Task A_stopped_heartbeat_sends_nothing_even_if_its_timer_fires_once_more()
    {
        var rig = await StartedAsync();
        await using var plugin = rig.Plugin;
        await rig.Conn.DeliverAsync(Motion, "ON");
        await rig.Conn.DeliverAsync(Motion, "OFF");

        rig.Clock.FireQueuedCallbacks();

        Beats(rig.Events).Should().Be(1);
    }

    [Fact]
    public async Task A_report_waiting_for_the_lease_cannot_take_it_after_the_plugin_stopped()
    {
        var rig = await StartedAsync(lease: true);
        rig.Ownership!.AcquireBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = rig.Conn.DeliverAsync(Motion, "ON");
        delivered.IsCompleted.Should().BeFalse("the first beat is waiting for the lock provider");

        var stopping = rig.Plugin.StopAsync(CancellationToken.None);
        rig.Ownership.AcquireBarrier.SetResult();
        await stopping;
        await delivered;
        await rig.Plugin.DisposeAsync();

        rig.Ownership.HeldLeases.Should().Be(0);
        Beats(rig.Events).Should().Be(0, "nothing is reported on a lease that was granted to a plugin already stopped");
    }

    [Fact]
    public async Task A_lease_held_before_the_plugin_stopped_is_released_and_not_taken_again()
    {
        var rig = await StartedAsync(lease: true);
        await rig.Conn.DeliverAsync(Motion, "ON");
        rig.Ownership!.HeldLeases.Should().Be(1);

        await rig.Plugin.StopAsync(CancellationToken.None);
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
        await rig.Plugin.DisposeAsync();

        rig.Ownership.HeldLeases.Should().Be(0);
        Beats(rig.Events).Should().Be(1);
    }

    [Fact]
    public async Task A_host_token_that_fires_while_a_report_holds_the_lease_gate_does_not_make_stop_throw_or_leak_the_lease()
    {
        var rig = await StartedAsync(lease: true);
        await rig.Conn.DeliverAsync(Motion, "ON");
        rig.Ownership!.HeldLeases.Should().Be(1);
        rig.Ownership.ProbeBarrier = new TaskCompletionSource();
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);

        using var cts = new CancellationTokenSource();
        var stopping = rig.Plugin.StopAsync(cts.Token);
        await cts.CancelAsync();
        await stopping;

        rig.Ownership.HeldLeases.Should().Be(0);
        rig.Ownership.ProbeBarrier.SetResult();
        Beats(rig.Events).Should().Be(1, "the tick that was probing the lease reports nothing once the plugin stopped");
        await rig.Plugin.DisposeAsync();
    }

    private static FakePluginHostServices Host(FakeEvents events, FakeMqttAccess mqtt)
    {
        var host = new FakePluginHostServices();
        host.With<IMqttBroker>(mqtt);
        host.With<IDeviceReadAccess>(FakeDevices.WithCamera());
        host.With<IDeviceEventContribution>(events);
        return host;
    }
}
