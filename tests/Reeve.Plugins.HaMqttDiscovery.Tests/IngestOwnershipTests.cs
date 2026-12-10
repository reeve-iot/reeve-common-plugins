using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Shared.Mqtt;
using Reeve.Plugins.HaMqttDiscovery;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class IngestOwnershipTests
{
    private const string IngestLease = "mqtt-ingest";
    private const string SingleLevelConfig = "homeassistant/+/+/config";
    private const string NodeLevelConfig = "homeassistant/+/+/+/config";
    private const string TemperatureTopic = "node/sensor/t/state";
    private const string HumidityTopic = "node/sensor/h/state";
    private const string AvailabilityTopic = "node/online";

    [Fact]
    public async Task Only_the_lease_holder_connects_and_a_follower_opens_no_broker_connection()
    {
        var board = new LeaseBoard();
        await using var a = await Replica.StartAsync(board);
        await Eventually(() => a.IsSubscribed(SingleLevelConfig) && board.IsHeld(IngestLease));
        await using var b = await Replica.StartAsync(board);

        await a.DiscoverNodeAsync();

        await Eventually(() => a.IsSubscribed(TemperatureTopic) && a.IsSubscribed(HumidityTopic) && a.IsSubscribed(AvailabilityTopic));
        a.ActiveFilters.Should().BeEquivalentTo([SingleLevelConfig, NodeLevelConfig, TemperatureTopic, HumidityTopic, AvailabilityTopic]);
        await Task.Delay(Replica.Interval * 4);
        b.ConnectionsCreated.Should().Be(0, "a follower forwards to the holder and needs no broker session");
        a.ConnectionsCreated.Should().Be(1);
    }

    [Fact]
    public async Task The_holder_publishes_every_reading_of_a_device_in_one_state()
    {
        var board = new LeaseBoard();
        await using var a = await Replica.StartAsync(board);
        await Eventually(() => a.IsSubscribed(SingleLevelConfig) && board.IsHeld(IngestLease));
        await using var b = await Replica.StartAsync(board);
        await a.DiscoverNodeAsync();
        await Eventually(() => a.IsSubscribed(TemperatureTopic) && a.IsSubscribed(HumidityTopic) && a.IsSubscribed(AvailabilityTopic));

        await a.DeliverAsync(TemperatureTopic, "21.5");
        await a.DeliverAsync(HumidityTopic, "40");

        var state = a.EmittedStates[^1];
        state.Should().Contain("temperature").And.Contain("humidity",
            "the replica that heard the humidity reading also heard the temperature one");
        b.EmittedStates.Should().BeEmpty();
    }

    [Fact]
    public async Task A_holder_that_loses_its_lease_drops_its_connection_and_the_next_holder_connects_and_ingests()
    {
        var board = new LeaseBoard();
        await using var a = await Replica.StartAsync(board);
        await Eventually(() => a.IsSubscribed(SingleLevelConfig) && board.IsHeld(IngestLease));
        await using var b = await Replica.StartAsync(board);
        await a.DiscoverNodeAsync();
        await Eventually(() => a.IsSubscribed(TemperatureTopic));

        board.Revoke(nextHolder: b);

        await Eventually(() => a.OpenConnections == 0);
        a.ActiveFilters.Should().BeEmpty();
        await Eventually(() => b.IsSubscribed(SingleLevelConfig));
        await b.DiscoverNodeAsync();
        await Eventually(() => b.IsSubscribed(TemperatureTopic) && b.IsSubscribed(HumidityTopic) && b.IsSubscribed(AvailabilityTopic));
        await b.DeliverAsync(TemperatureTopic, "21.5");
        b.EmittedStates.Should().ContainSingle();
    }

    [Fact]
    public async Task A_lost_lease_is_taken_again_at_once_on_a_fresh_connection_that_starts_from_the_retained_replay()
    {
        var board = new LeaseBoard();
        await using var a = await Replica.StartAsync(board, ownershipInterval: TimeSpan.FromMinutes(1));
        await Eventually(() => a.IsSubscribed(SingleLevelConfig));
        await a.DiscoverNodeAsync();
        await Eventually(() => a.IsSubscribed(TemperatureTopic));

        board.Revoke();

        await Eventually(() => a.ConnectionsCreated == 2 && a.IsSubscribed(SingleLevelConfig));
        a.OpenConnections.Should().Be(1);
        a.IsSubscribed(TemperatureTopic).Should().BeFalse("device topics come back with the discovery replay");
        (await a.Plugin.RedescribeDeviceAsync("node", new RedescribeOptions(), default))
            .Should().NotBeOfType<RedescribeResult.Described>("the previous tenure's registry is gone");
        await a.DiscoverNodeAsync();
        await Eventually(() => a.IsSubscribed(TemperatureTopic) && a.IsSubscribed(HumidityTopic) && a.IsSubscribed(AvailabilityTopic));
    }

    [Fact]
    public async Task A_lease_that_cannot_be_probed_at_all_cycles_quietly_after_the_first_loss()
    {
        var logger = new RecordingLogger();
        await using var a = await Replica.StartAsync(new UnprobeableOwnership(), logger: logger);

        await Eventually(() => a.ConnectionsCreated >= 3);

        logger.Warnings.Should().HaveCountLessThanOrEqualTo(2, "the first cycle explains itself; the rest are debug");
    }

    [Fact]
    public async Task A_holder_keeps_its_lease_and_connection_while_its_broker_link_is_down()
    {
        var board = new LeaseBoard();
        var logger = new RecordingLogger();
        await using var a = await Replica.StartAsync(board, logger: logger);
        await a.DiscoverNodeAsync();
        await Eventually(() => a.IsSubscribed(TemperatureTopic));
        await using var b = await Replica.StartAsync(board);

        a.BrokerReachable = false;
        await Task.Delay(Replica.Interval * 8);
        a.BrokerReachable = true;

        a.ConnectionsCreated.Should().Be(1, "the framework reconnects the one session; the lease is not given up");
        a.IsSubscribed(TemperatureTopic).Should().BeTrue();
        b.ConnectionsCreated.Should().Be(0);
        await a.DeliverAsync(TemperatureTopic, "21.5");
        a.EmittedStates.Should().ContainSingle();
        logger.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_stopped_holder_releases_the_lease_and_a_follower_takes_over()
    {
        var board = new LeaseBoard();
        var a = await Replica.StartAsync(board);
        await Eventually(() => a.IsSubscribed(SingleLevelConfig));
        await using var b = await Replica.StartAsync(board);

        await a.Plugin.StopAsync(CancellationToken.None);

        a.OpenConnections.Should().Be(0);
        await Eventually(() => b.IsSubscribed(SingleLevelConfig));
        await a.DisposeAsync();
    }

    [Fact]
    public async Task A_message_still_in_flight_on_a_closed_connection_is_ignored()
    {
        var board = new LeaseBoard();
        await using var a = await Replica.StartAsync(board);
        await Eventually(() => a.IsSubscribed(SingleLevelConfig));
        var discovery = a.HandlerFor("homeassistant/lock/door/config");

        board.Revoke(nextHolder: Replica.Create(board));
        await Eventually(() => a.OpenConnections == 0);
        await discovery(new MqttInboundMessage("homeassistant/lock/door/config", LockConfig), CancellationToken.None);

        a.DiscoveredCount.Should().Be(0, "a replica that closed its connection must not describe devices to the host");
    }

    [Fact]
    public async Task A_burst_still_settling_when_the_lease_is_lost_is_never_published()
    {
        var board = new LeaseBoard();
        var clock = new ManualTimeProvider();
        await using var a = await Replica.StartAsync(board, settleSeconds: "2", clock: clock);
        await Eventually(() => a.IsSubscribed(SingleLevelConfig));
        await using var b = await Replica.StartAsync(board);

        await a.DeliverAsync("homeassistant/lock/door/config", LockConfig, retained: true);
        board.Revoke(nextHolder: b);
        await Eventually(() => a.OpenConnections == 0);
        clock.Advance(TimeSpan.FromSeconds(60));

        a.DiscoveredCount.Should().Be(0, "a replica that lost the lease must not describe devices to the host");
    }

    [Fact]
    public async Task A_new_holder_numbers_switches_from_the_map_the_previous_holder_stored()
    {
        var board = new LeaseBoard();
        var settings = new RecordingSettings();
        var instanceId = Guid.NewGuid();
        var clock = new ManualTimeProvider();
        await using var a = await Replica.StartAsync(board, settleSeconds: "2", settings: settings, instanceId: instanceId, clock: clock);
        await Eventually(() => a.IsSubscribed(SingleLevelConfig));
        await using var b = await Replica.StartAsync(board, settleSeconds: "2", settings: settings, instanceId: instanceId, clock: clock);
        foreach (var id in new[] { "b", "a" })
            await a.DeliverAsync($"homeassistant/switch/{id}/config", SwitchConfig(id), retained: true);
        clock.Advance(TimeSpan.FromSeconds(3));
        await a.WhenDiscoveredAsync(1);

        board.Revoke(nextHolder: b);
        await Eventually(() => b.IsSubscribed(SingleLevelConfig));
        foreach (var id in new[] { "c", "b", "a" })
            await b.DeliverAsync($"homeassistant/switch/{id}/config", SwitchConfig(id), retained: true);
        clock.Advance(TimeSpan.FromSeconds(3));
        await b.WhenDiscoveredAsync(1);

        Numbers(a.Discovered[0]).Should().Equal(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 });
        Numbers(b.Discovered[0]).Should().Equal(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2, ["c"] = 3 },
            "a switch keeps its channel number across a failover and a new one takes the next unused number");
    }

    [Fact]
    public async Task A_follower_forwards_a_typed_command_to_the_holder_which_publishes_it()
    {
        var board = new LeaseBoard();
        await using var holder = await Replica.StartAsync(board);
        await Eventually(() => holder.IsSubscribed(SingleLevelConfig));
        await holder.DeliverAsync("homeassistant/lock/door/config", LockConfig);
        await using var follower = await Replica.StartAsync(board);

        await follower.Plugin.SendDeviceCommandAsync(
            "door", DeviceCommand.Single(DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Locked)), CancellationToken.None);

        holder.Published.Should().ContainSingle().Which.Should().Be(("home/lock/set", "LOCK"));
        board.Forwarded.Should().ContainSingle().Which.Should().Be(IngestLease);
        follower.ConnectionsCreated.Should().Be(0);
    }

    [Fact]
    public async Task A_follower_forwards_a_raw_command_and_a_resync_to_the_holder()
    {
        var board = new LeaseBoard();
        await using var holder = await Replica.StartAsync(board);
        await Eventually(() => holder.IsSubscribed(SingleLevelConfig));
        await holder.DeliverAsync("homeassistant/lock/door/config", LockConfig);
        await using var follower = await Replica.StartAsync(board);

        await follower.Plugin.SendDeviceCommandAsync("door", "set", """{"lock_state":"LOCK"}""", CancellationToken.None);
        await follower.Plugin.TriggerResyncAsync(CancellationToken.None);

        holder.Published.Should().ContainSingle().Which.Should().Be(("home/lock/set", "LOCK"));
        holder.RetainedPublished.Should().ContainSingle().Which.Should().Be(("homeassistant/status", "online"));
        board.Forwarded.Should().Equal(IngestLease, IngestLease);
    }

    [Fact]
    public async Task A_follower_refuses_a_raw_command_that_is_not_one_json_object_without_forwarding_it()
    {
        var board = new LeaseBoard();
        await using var holder = await Replica.StartAsync(board);
        await Eventually(() => holder.IsSubscribed(SingleLevelConfig));
        await holder.DeliverAsync("homeassistant/lock/door/config", LockConfig);
        await using var follower = await Replica.StartAsync(board);

        var send = () => follower.Plugin.SendDeviceCommandAsync("door", "set", """["LOCK"]""", CancellationToken.None);

        (await send.Should().ThrowAsync<ArgumentException>().WithParameterName("payloadJson"))
            .Which.Message.Should().Contain("it is a JSON array");
        board.Forwarded.Should().BeEmpty();
        holder.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task The_holder_publishes_a_command_itself_without_a_hop()
    {
        var board = new LeaseBoard();
        await using var holder = await Replica.StartAsync(board);
        await Eventually(() => holder.IsSubscribed(SingleLevelConfig));
        await holder.DeliverAsync("homeassistant/lock/door/config", LockConfig);

        await holder.Plugin.SendDeviceCommandAsync(
            "door", DeviceCommand.Single(DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Locked)), CancellationToken.None);

        holder.Published.Should().ContainSingle();
        board.Forwarded.Should().BeEmpty();
    }

    [Fact]
    public async Task A_forwarded_command_that_may_have_run_is_reported_once_and_never_retried()
    {
        var board = new LeaseBoard();
        await using var holder = await Replica.StartAsync(board);
        await Eventually(() => holder.IsSubscribed(SingleLevelConfig));
        await holder.DeliverAsync("homeassistant/lock/door/config", LockConfig);
        await using var follower = await Replica.StartAsync(board);
        board.FailNextForward = new PluginHolderCallUnconfirmedException(IngestLease);

        var send = () => follower.Plugin.SendDeviceCommandAsync(
            "door", DeviceCommand.Single(DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Locked)), CancellationToken.None);

        await send.Should().ThrowAsync<PluginHolderCallUnconfirmedException>();
        board.Forwarded.Should().ContainSingle();
    }

    [Fact]
    public async Task A_command_while_no_replica_holds_the_connection_fails_as_never_run()
    {
        var board = new LeaseBoard { Closed = true };
        await using var follower = await Replica.StartAsync(board);
        await Eventually(() => follower.Attempts > 0);

        var send = () => follower.Plugin.SendDeviceCommandAsync("door", "set", """{"lock_state":"LOCK"}""", CancellationToken.None);

        (await send.Should().ThrowAsync<PluginHolderUnavailableException>())
            .Which.Reason.Should().Be(PluginHolderUnavailableReason.NoHolder);
    }

    [Fact]
    public async Task A_follower_answers_a_redescribe_as_not_the_owner()
    {
        var board = new LeaseBoard();
        await using var holder = await Replica.StartAsync(board);
        await Eventually(() => holder.IsSubscribed(SingleLevelConfig));
        await using var follower = await Replica.StartAsync(board);
        await Eventually(() => follower.Attempts > 0);

        (await follower.Plugin.RedescribeDeviceAsync("door", new RedescribeOptions(), default))
            .Should().BeOfType<RedescribeResult.NotOwner>();
    }

    [Fact]
    public async Task A_command_for_a_device_with_no_known_command_topic_fails_instead_of_passing_as_sent()
    {
        await using var replica = await Replica.StartAsync(new LeaseBoard());
        await Eventually(() => replica.IsSubscribed(SingleLevelConfig));

        var typed = () => replica.Plugin.SendDeviceCommandAsync(
            "door", DeviceCommand.Single(DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Locked)), CancellationToken.None);
        var untyped = () => replica.Plugin.SendDeviceCommandAsync("door", "set", """{"lock_state":"LOCK"}""", CancellationToken.None);

        await typed.Should().ThrowAsync<KeyNotFoundException>();
        await untyped.Should().ThrowAsync<KeyNotFoundException>();
        replica.Published.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("mqtt://broker.local")]
    [InlineData("broker.local:1883")]
    public async Task A_broker_host_that_is_missing_or_not_a_bare_address_is_not_configured(string? host)
    {
        var board = new LeaseBoard();
        await using var replica = Replica.Create(board, host: host);

        await replica.Plugin.StartAsync(CancellationToken.None);
        await Task.Delay(Replica.Interval * 2);

        var health = replica.Plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().Contain("Host");
        replica.ConnectionsCreated.Should().Be(0);
        board.IsHeld(IngestLease).Should().BeFalse();
    }

    [Fact]
    public async Task A_standby_reports_its_own_lease_attempt_and_claims_nothing_about_a_holder()
    {
        var board = new LeaseBoard { Closed = true };
        await using var standby = await Replica.StartAsync(board);
        var health = await HealthWhen(standby, report => report.Status != PluginHealthStatus.Unknown);

        health.Status.Should().Be(PluginHealthStatus.Healthy);
        health.Message.Should().StartWith("Standby").And.NotContain("another replica");
    }

    [Fact]
    public async Task A_replica_that_takes_the_lease_but_cannot_connect_reports_the_error_and_releases_the_lease()
    {
        var board = new LeaseBoard();
        await using var replica = Replica.Create(board, connectFailure: new InvalidOperationException("The broker is not on the granted host list."));
        await replica.Plugin.StartAsync(CancellationToken.None);

        var health = await HealthWhen(replica, report => report.Status == PluginHealthStatus.Unhealthy);

        health.Message.Should().Contain("not on the granted host list");
        await Eventually(() => !board.IsHeld(IngestLease));
    }

    [Fact]
    public async Task A_replica_that_cannot_read_the_stored_channel_map_does_not_ingest_and_reports_the_error()
    {
        var board = new LeaseBoard();
        var settings = new RecordingSettings { FailReads = true };
        await using var replica = await Replica.StartAsync(board, settings: settings);

        var health = await HealthWhen(replica, report => report.Status == PluginHealthStatus.Unhealthy);

        health.Message.Should().Contain("channel-number map");
        replica.ConnectionsCreated.Should().Be(0, "a replica that cannot read the stored map must not number channels");

        settings.FailReads = false;
        await Eventually(() => replica.IsSubscribed(SingleLevelConfig));
        replica.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy,
            "the replica released the lease after the failed read and took it again");
    }

    [Fact]
    public async Task A_lease_check_that_throws_reports_degraded()
    {
        await using var replica = await Replica.StartAsync(new ThrowingOwnership());

        var health = await HealthWhen(replica, report => report.Status == PluginHealthStatus.Degraded);

        health.Message.Should().Contain("could not be checked");
    }

    [Fact]
    public async Task A_holder_reports_degraded_while_a_device_waits_for_its_channel_numbers_to_be_saved()
    {
        var settings = new RecordingSettings { FailSaves = true };
        var clock = new ManualTimeProvider();
        await using var holder = await Replica.StartAsync(new LeaseBoard(), settings: settings, clock: clock);
        await Eventually(() => holder.IsSubscribed(SingleLevelConfig));

        await holder.DeliverAsync("homeassistant/switch/a/config", SwitchConfig("a"), retained: false);

        holder.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        holder.Plugin.GetHealth().Message.Should().Contain("channel numbers");
        holder.Discovered.Should().BeEmpty();

        await clock.WhenAnyTimerArmedAsync();
        settings.FailSaves = false;
        clock.Advance(TimeSpan.FromSeconds(1));

        await holder.WhenDiscoveredAsync(1);
        holder.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_config_for_a_device_held_past_the_burst_maximum_is_flushed_at_once()
    {
        var settings = new RecordingSettings { FailSaves = true };
        var clock = new ManualTimeProvider();
        await using var holder = await Replica.StartAsync(new LeaseBoard(), settleSeconds: "2", settings: settings, clock: clock,
            extra: new Dictionary<string, string> { ["RetainedConfigSettleMaximumSeconds"] = "5" });
        await Eventually(() => holder.IsSubscribed(SingleLevelConfig));
        await holder.DeliverAsync("homeassistant/switch/a/config", SwitchConfig("a"), retained: true);
        clock.Advance(TimeSpan.FromSeconds(2));
        await clock.WhenAnyTimerArmedAsync();
        var attempts = settings.SaveAttempts;
        attempts.Should().Be(1);

        clock.Advance(TimeSpan.FromSeconds(30));
        await clock.WhenAnyTimerArmedAsync();
        settings.SaveAttempts.Should().Be(attempts + 1, "past the burst maximum a failed save is retried on the backoff, not in a loop");

        settings.FailSaves = false;
        await holder.DeliverAsync("homeassistant/switch/b/config", SwitchConfig("b"), retained: false);

        await holder.WhenDiscoveredAsync(1);
        Numbers(holder.Discovered[0]).Should().Equal(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 });
    }

    [Fact]
    public async Task A_config_settled_past_the_burst_maximum_is_flushed_off_the_call_that_delivered_it()
    {
        var settings = new RecordingSettings { FailSaves = true };
        var clock = new ManualTimeProvider();
        await using var holder = await Replica.StartAsync(new LeaseBoard(), settleSeconds: "2", settings: settings, clock: clock,
            extra: new Dictionary<string, string> { ["RetainedConfigSettleMaximumSeconds"] = "5" });
        await Eventually(() => holder.IsSubscribed(SingleLevelConfig));
        await holder.DeliverAsync("homeassistant/switch/a/config", SwitchConfig("a"), retained: true);
        clock.Advance(TimeSpan.FromSeconds(2));
        await clock.WhenAnyTimerArmedAsync();
        clock.Advance(TimeSpan.FromSeconds(30));
        await clock.WhenAnyTimerArmedAsync();

        var savedOnDeliveringCall = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        settings.OnSave = () => savedOnDeliveringCall.TrySetResult(delivering);
        Task delivered;
        delivering = true;
        try { delivered = holder.DeliverAsync("homeassistant/switch/b/config", SwitchConfig("b"), retained: true); }
        finally { delivering = false; }
        await delivered;

        (await savedOnDeliveringCall.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeFalse(
            "a flush that ran inside the delivering call would save and fail while the call holds the retained-config lock");
        settings.FailSaves = false;
        clock.Advance(TimeSpan.FromSeconds(1));
        await holder.WhenDiscoveredAsync(1);
        Numbers(holder.Discovered[0]).Should().Equal(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 });
    }

    [ThreadStatic]
    private static bool delivering;

    [Fact]
    public async Task A_failed_save_is_retried_on_a_backoff_from_100_ms_doubling_to_30_s()
    {
        var settings = new RecordingSettings { FailSaves = true };
        var clock = new ManualTimeProvider();
        await using var holder = await Replica.StartAsync(new LeaseBoard(), settings: settings, clock: clock);
        await Eventually(() => holder.IsSubscribed(SingleLevelConfig));
        await holder.DeliverAsync("homeassistant/switch/a/config", SwitchConfig("a"), retained: false);
        settings.SaveAttempts.Should().Be(1);

        var attempts = 1;
        foreach (var milliseconds in new[] { 100, 200, 400, 800, 1_600, 3_200, 6_400, 12_800, 25_600, 30_000, 30_000 })
        {
            await clock.WhenAnyTimerArmedAsync();
            settings.SaveAttempts.Should().Be(attempts);
            (clock.NextDueAt - clock.GetUtcNow()).Should().Be(TimeSpan.FromMilliseconds(milliseconds), $"retry {attempts} waits {milliseconds} ms");
            clock.Advance(TimeSpan.FromMilliseconds(milliseconds));
            attempts++;
        }
        await clock.WhenAnyTimerArmedAsync();
        settings.SaveAttempts.Should().Be(attempts);
    }

    [Fact]
    public async Task A_settle_delay_under_a_millisecond_flushes_off_the_call_that_delivered_the_config()
    {
        var settings = new RecordingSettings();
        await using var holder = await Replica.StartAsync(new LeaseBoard(), settleSeconds: "0.0005", settings: settings, clock: new ManualTimeProvider());
        await Eventually(() => holder.IsSubscribed(SingleLevelConfig));

        var savedOnDeliveringCall = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        settings.OnSave = () => savedOnDeliveringCall.TrySetResult(delivering);
        Task delivered;
        delivering = true;
        try { delivered = holder.DeliverAsync("homeassistant/switch/a/config", SwitchConfig("a"), retained: true); }
        finally { delivering = false; }
        await delivered;

        (await savedOnDeliveringCall.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeFalse(
            "a timer shorter than a millisecond completes at once, and the flush must still leave the delivering call");
        await holder.WhenDiscoveredAsync(1);
    }

    [Fact]
    public async Task A_retry_that_publishes_a_device_restarts_the_backoff_for_the_devices_still_failing()
    {
        var settings = new RecordingSettings();
        var clock = new ManualTimeProvider();
        var refusals = 0;
        await using var holder = await Replica.StartAsync(new LeaseBoard(), settleSeconds: "2", settings: settings, clock: clock,
            refuse: device =>
            {
                if (device.SourceId != "door") return false;
                Interlocked.Increment(ref refusals);
                return true;
            });
        await Eventually(() => holder.IsSubscribed(SingleLevelConfig));
        await holder.DeliverAsync("homeassistant/lock/door/config", LockConfig, retained: true);
        clock.Advance(TimeSpan.FromSeconds(2));
        foreach (var milliseconds in new[] { 100, 200, 400 })
        {
            await clock.WhenAnyTimerArmedAsync();
            clock.Advance(TimeSpan.FromMilliseconds(milliseconds));
        }
        await clock.WhenAnyTimerArmedAsync();
        Volatile.Read(ref refusals).Should().Be(4);

        settings.FailSaves = true;
        await holder.DeliverAsync("homeassistant/switch/a/config", SwitchConfig("a"), retained: false);
        settings.FailSaves = false;
        clock.Advance(TimeSpan.FromMilliseconds(800));
        await holder.WhenDiscoveredAsync(1);
        await clock.WhenAnyTimerArmedAsync();
        Volatile.Read(ref refusals).Should().Be(5);

        clock.Advance(TimeSpan.FromMilliseconds(100));
        await clock.WhenAnyTimerArmedAsync();
        Volatile.Read(ref refusals).Should().Be(6, "a step that published a device starts the backoff again at 100 ms");
    }

    [Fact]
    public async Task A_holder_whose_broker_link_is_down_reports_degraded()
    {
        await using var holder = await Replica.StartAsync(new LeaseBoard());
        await Eventually(() => holder.IsSubscribed(SingleLevelConfig));
        holder.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);

        holder.BrokerReachable = false;

        holder.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
    }

    [Fact]
    public async Task The_replica_that_took_the_lease_runs_a_forwarded_command_itself_while_it_connects()
    {
        var settings = new RecordingSettings();
        var board = new LeaseBoard { Closed = true };
        await using var holder = await Replica.StartAsync(board, settings: settings);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        settings.Gate = gate.Task;
        board.Closed = false;
        await Eventually(() => board.IsHeld(IngestLease) && settings.GateTaken);
        await using var follower = await Replica.StartAsync(board);
        await Eventually(() => follower.Attempts > 0);

        var send = () => follower.Plugin.SendDeviceCommandAsync("door", "set", """{"lock_state":"LOCK"}""", CancellationToken.None);

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("not connected",
            "the holder ran the call and refused it, instead of forwarding it a second time");
    }

    [Fact]
    public async Task A_cancelled_forward_and_a_failed_resync_reach_the_caller_unchanged()
    {
        var board = new LeaseBoard();
        await using var holder = await Replica.StartAsync(board);
        await Eventually(() => holder.IsSubscribed(SingleLevelConfig));
        await using var follower = await Replica.StartAsync(board);

        board.FailNextForward = new OperationCanceledException();
        var send = () => follower.Plugin.SendDeviceCommandAsync("door", "set", """{"lock_state":"LOCK"}""", CancellationToken.None);
        await send.Should().ThrowAsync<OperationCanceledException>();

        board.FailNextForward = new PluginHolderCallUnconfirmedException(IngestLease);
        var resync = () => follower.Plugin.TriggerResyncAsync(CancellationToken.None);
        await resync.Should().ThrowAsync<PluginHolderCallUnconfirmedException>();
        board.Forwarded.Should().HaveCount(2);
        holder.RetainedPublished.Should().BeEmpty();
    }

    [Fact]
    public async Task A_state_is_published_with_the_time_it_was_received()
    {
        await using var a = await Replica.StartAsync(new LeaseBoard());
        await a.DiscoverNodeAsync();
        await Eventually(() => a.IsSubscribed(TemperatureTopic));

        var before = DateTimeOffset.UtcNow;
        await a.DeliverAsync(TemperatureTopic, "21.5");
        var after = DateTimeOffset.UtcNow;

        a.EmittedTimes.Should().ContainSingle().Which.Should().BeOnOrAfter(before).And.BeOnOrBefore(after,
            "single-delivery ingest gives the host a time every copy of this reading would share");
    }

    [Fact]
    public async Task A_restarted_plugin_subscribes_again()
    {
        await using var a = await Replica.StartAsync(new LeaseBoard());
        await Eventually(() => a.IsSubscribed(SingleLevelConfig));

        await a.RestartAsync();

        await Eventually(() => a.IsSubscribed(SingleLevelConfig));
        a.OpenConnections.Should().Be(1);
    }

    [Fact]
    public async Task A_reading_reports_only_the_key_the_topic_it_arrived_on_carried()
    {
        await using var a = await Replica.StartAsync(new LeaseBoard());
        await a.DiscoverNodeAsync();
        await Eventually(() => a.IsSubscribed(TemperatureTopic) && a.IsSubscribed(HumidityTopic));

        await a.DeliverAsync(TemperatureTopic, "21.5");
        await a.DeliverAsync(HumidityTopic, "40");

        a.EmittedReportedKeys[^1].Should().BeEquivalentTo(["sensor.humidity"],
            "the temperature in that same published state came out of the accumulated cache, not out of this message");
    }

    [Fact]
    public async Task A_retained_replay_reports_no_keys_at_all()
    {
        await using var a = await Replica.StartAsync(new LeaseBoard());
        await a.DiscoverNodeAsync();
        await Eventually(() => a.IsSubscribed(TemperatureTopic));

        await a.DeliverAsync(TemperatureTopic, "21.5", retained: true);

        a.EmittedReportedKeys[^1].Should().NotBeNull().And.BeEmpty();
    }

    private static Dictionary<string, int> Numbers(TypedDiscoveredDevice device) =>
        ((DiscoveredSwitchDevice)device).Channels.ToDictionary(c => c.SourceId!, c => c.Index);

    private static async Task<PluginHealthReport> HealthWhen(Replica replica, Func<PluginHealthReport, bool> condition)
    {
        var report = replica.Plugin.GetHealth();
        await Eventually(() => condition(report = replica.Plugin.GetHealth()));
        return report;
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition did not hold within 5 s.");
            }

            await Task.Delay(10);
        }
    }

    private const string LockConfig = """
        {"unique_id":"door_lock","name":"Door","command_topic":"home/lock/set","state_topic":"home/lock/state","device":{"identifiers":["door"],"name":"Door"}}
        """;

    private static string SwitchConfig(string id) => System.Text.Json.JsonSerializer.Serialize(new
    {
        unique_id = id, state_topic = $"device/{id}/state", command_topic = $"device/{id}/set",
        device = new { identifiers = new[] { "relay-board" }, name = "Relay board" }
    });

    private sealed class Replica : IAsyncDisposable
    {
        public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(40);

        private readonly Dictionary<string, MqttSubscription> active = [];
        private readonly List<string> emitted = [];
        private readonly List<DateTimeOffset?> emittedTimes = [];
        private readonly List<IReadOnlySet<string>?> emittedReportedKeys = [];
        private DiscoveryRecorder discovered = null!;
        private readonly List<(string Topic, string Payload)> published = [];
        private readonly List<(string Topic, string Payload)> retainedPublished = [];
        private HaMqttDiscoveryPlugin plugin = null!;
        private int connectionsCreated;
        private int connectionsDisposed;

        public volatile bool BrokerReachable = true;

        public CountingOwnership? Ownership { get; private set; }

        public HaMqttDiscoveryPlugin Plugin => plugin;

        public int ConnectionsCreated => Volatile.Read(ref connectionsCreated);

        public int ConnectionsDisposed => Volatile.Read(ref connectionsDisposed);

        public int OpenConnections => ConnectionsCreated - ConnectionsDisposed;

        public int Attempts => Ownership?.Attempts ?? 0;

        public IReadOnlyList<(string Topic, string Payload)> Published
        {
            get { lock (published) return published.ToArray(); }
        }

        public IReadOnlyList<(string Topic, string Payload)> RetainedPublished
        {
            get { lock (published) return retainedPublished.ToArray(); }
        }

        public IReadOnlyList<TypedDiscoveredDevice> Discovered => discovered.Devices;

        public int DiscoveredCount => Discovered.Count;

        public Task WhenDiscoveredAsync(int count) => discovered.WhenCountAsync(count);

        public IReadOnlyList<DateTimeOffset?> EmittedTimes
        {
            get { lock (emittedTimes) return emittedTimes.ToArray(); }
        }

        public IReadOnlyList<IReadOnlySet<string>?> EmittedReportedKeys
        {
            get { lock (emittedReportedKeys) return emittedReportedKeys.ToArray(); }
        }

        public IReadOnlyCollection<string> ActiveFilters
        {
            get { lock (active) return active.Keys.ToArray(); }
        }

        public IReadOnlyList<string> EmittedStates
        {
            get { lock (emitted) return emitted.ToArray(); }
        }

        public bool IsSubscribed(string filter)
        {
            lock (active) return active.ContainsKey(filter);
        }

        public static async Task<Replica> StartAsync(
            LeaseBoard board, TimeSpan? ownershipInterval = null, ILogger? logger = null,
            string? settleSeconds = null, RecordingSettings? settings = null, Guid? instanceId = null, Dictionary<string, string>? extra = null,
            TimeProvider? clock = null, Func<TypedDiscoveredDevice, bool>? refuse = null)
        {
            var replica = Create(board, ownershipInterval: ownershipInterval, logger: logger,
                settleSeconds: settleSeconds, settings: settings, instanceId: instanceId, extra: extra, clock: clock, refuse: refuse);
            await replica.plugin.StartAsync(CancellationToken.None);
            return replica;
        }

        public static async Task<Replica> StartAsync(IPluginConnectionOwnership ownership, ILogger? logger = null)
        {
            var replica = Create(ownership: ownership, logger: logger);
            await replica.plugin.StartAsync(CancellationToken.None);
            return replica;
        }

        public static Replica Create(
            LeaseBoard? board = null, IPluginConnectionOwnership? ownership = null, TimeSpan? ownershipInterval = null, ILogger? logger = null, string? settleSeconds = null, RecordingSettings? settings = null,
            Guid? instanceId = null, Dictionary<string, string>? extra = null, string? host = "broker.local", Exception? connectFailure = null,
            TimeProvider? clock = null, Func<TypedDiscoveredDevice, bool>? refuse = null)
        {
            var replica = new Replica();
            var egress = Substitute.For<IMqttBroker>();
            egress.Open(Arg.Any<MqttConnectionOptions>())
                .Returns(_ => connectFailure is null ? replica.NewConnection() : throw connectFailure);

            var sink = Substitute.For<IDeviceEventSink>();
            sink.When(s => s.DeviceStateChangedAsync(Arg.Any<string>(), Arg.Any<CanonicalDevice>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()))
                .Do(ci =>
                {
                    lock (replica.emitted) replica.emitted.Add((string?)ci[2] ?? string.Empty);
                    lock (replica.emittedTimes) replica.emittedTimes.Add(((CanonicalDevice)ci[1]).LastUpdateUtc);
                    lock (replica.emittedReportedKeys) replica.emittedReportedKeys.Add(((CanonicalDevice)ci[1]).ReportedKeys);
                });
            replica.discovered = DiscoveryRecorder.AttachTo(sink, refuse);

            if (board is not null)
            {
                replica.Ownership = board.Ownership(replica);
                ownership = replica.Ownership;
            }

            var services = Substitute.For<IPluginHostServices>();
            services.Logger.Returns(logger ?? NullLogger.Instance);
            services.DeviceEvents.Returns(sink);
            services.TryGet<IMqttBroker>().Returns(egress);
            services.TryGet<IPluginConnectionOwnership>().Returns(ownership);
            if (settings is not null) services.TryGet<ISettingsStoreAccess>().Returns(settings);

            var config = new Dictionary<string, string>();
            if (host is not null) config["Host"] = host;
            if (settleSeconds is not null) config["RetainedConfigSettleSeconds"] = settleSeconds;
            foreach (var (key, value) in extra ?? []) config[key] = value;

            replica.plugin = new HaMqttDiscoveryPlugin(instanceId ?? Guid.NewGuid(), config, services, clock ?? TimeProvider.System)
            {
                OwnershipInterval = ownershipInterval ?? Interval,
                LeaseProbeInterval = Interval,
            };
            return replica;
        }

        private IMqttConnection NewConnection()
        {
            Interlocked.Increment(ref connectionsCreated);
            var disposed = false;
            var started = false;
            var connection = Substitute.For<IMqttConnection>();
            connection.When(c => c.SubscribeAsync(Arg.Any<MqttSubscription>(), Arg.Any<CancellationToken>()))
                .Do(ci =>
                {
                    var subscription = (MqttSubscription)ci[0];
                    lock (active) if (!disposed) active[subscription.TopicFilter] = subscription;
                });
            connection.When(c => c.UnsubscribeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
                .Do(ci => { lock (active) active.Remove((string)ci[0]); });
            connection.When(c => c.ConnectAsync(Arg.Any<CancellationToken>())).Do(_ => started = true);
            connection.IsConnected.Returns(_ => started && !disposed && BrokerReachable);
            connection.When(c => c.PublishAsync(Arg.Any<MqttOutboundMessage>(), Arg.Any<CancellationToken>()))
                .Do(ci =>
                {
                    var message = (MqttOutboundMessage)ci[0];
                    lock (published) (message.Retain ? retainedPublished : published).Add((message.Topic, message.Payload));
                });
            connection.DisposeAsync().Returns(_ =>
            {
                lock (active)
                {
                    if (!disposed)
                    {
                        disposed = true;
                        active.Clear();
                        Interlocked.Increment(ref connectionsDisposed);
                    }
                }

                return ValueTask.CompletedTask;
            });
            return connection;
        }

        public async Task DiscoverNodeAsync()
        {
            await Eventually(() => IsSubscribed(SingleLevelConfig));
            foreach (var (objectId, deviceClass, unit) in new[] { ("t", "temperature", "°C"), ("h", "humidity", "%") })
            {
                await DeliverAsync($"homeassistant/sensor/node_{objectId}/config", $$$"""
                    {"unique_id":"node_{{{objectId}}}","name":"{{{deviceClass}}}","state_topic":"node/sensor/{{{objectId}}}/state","availability_topic":"{{{AvailabilityTopic}}}","device_class":"{{{deviceClass}}}","unit_of_measurement":"{{{unit}}}","device":{"identifiers":["node"],"name":"Node"}}
                    """);
            }
        }

        public Func<MqttInboundMessage, CancellationToken, Task> HandlerFor(string topic)
        {
            lock (active) return active.Values.First(s => Matches(s.TopicFilter, topic)).Handler;
        }

        public Task DeliverAsync(string topic, string payload, bool retained = false)
        {
            MqttSubscription subscription;
            lock (active)
            {
                subscription = active.Values.FirstOrDefault(s => Matches(s.TopicFilter, topic))
                    ?? throw new InvalidOperationException($"No active subscription matches {topic}.");
            }

            return subscription.Handler(new MqttInboundMessage(topic, payload) { Retain = retained }, CancellationToken.None);
        }

        private static bool Matches(string filter, string topic)
        {
            var filterLevels = filter.Split('/');
            var topicLevels = topic.Split('/');
            return filterLevels.Length == topicLevels.Length
                && filterLevels.Zip(topicLevels).All(pair => pair.First == "+" || pair.First == pair.Second);
        }

        public async Task RestartAsync()
        {
            await plugin.StopAsync(CancellationToken.None);
            await plugin.StartAsync(CancellationToken.None);
        }

        public ValueTask DisposeAsync() => plugin.DisposeAsync();
    }

    private abstract class CountingOwnership : IPluginConnectionOwnership
    {
        private int attempts;

        public int Attempts => Volatile.Read(ref attempts);

        public bool IsMultiReplica => true;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref attempts);
            return Acquire(resourceId);
        }

        protected abstract Task<IPluginConnectionLease?> Acquire(string resourceId);
    }

    private sealed class UnprobeableOwnership : IPluginConnectionOwnership
    {
        public bool IsMultiReplica => true;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IPluginConnectionLease?>(new UnprobeableLease(resourceId));

        private sealed class UnprobeableLease(string resourceId) : IPluginConnectionLease
        {
            public string ResourceId => resourceId;

            public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) =>
                Task.FromException<bool>(new InvalidOperationException("The database is not answering."));

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingOwnership : IPluginConnectionOwnership
    {
        public bool IsMultiReplica => true;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default) =>
            Task.FromException<IPluginConnectionLease?>(new InvalidOperationException("The database did not answer."));
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly List<string> warnings = [];

        public IReadOnlyList<string> Warnings
        {
            get { lock (warnings) return warnings.ToArray(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                lock (warnings) warnings.Add(formatter(state, exception));
            }
        }
    }

    private sealed class LeaseBoard
    {
        private static readonly AsyncLocal<bool> RunningForwarded = new();
        private readonly object gate = new();
        private readonly Dictionary<string, BoardLease> holders = [];
        private readonly Dictionary<string, Replica> reservations = [];
        private readonly List<string> forwarded = [];

        public volatile bool Closed;

        public Exception? FailNextForward { get; set; }

        public IReadOnlyList<string> Forwarded
        {
            get { lock (gate) return forwarded.ToArray(); }
        }

        public CountingOwnership Ownership(Replica replica) => new BoardOwnership(this, replica);

        public void Revoke(Replica? nextHolder = null)
        {
            lock (gate)
            {
                if (nextHolder is not null)
                {
                    foreach (var resourceId in holders.Keys) reservations[resourceId] = nextHolder;
                }

                foreach (var lease in holders.Values) lease.Lose();
                holders.Clear();
            }
        }

        public bool IsHeld(string resourceId)
        {
            lock (gate) return holders.ContainsKey(resourceId);
        }

        private bool Holds(string resourceId, BoardLease lease)
        {
            lock (gate) return ReferenceEquals(holders.GetValueOrDefault(resourceId), lease);
        }

        private async Task ForwardAsync(Replica caller, string resourceId, Func<HaMqttDiscoveryPlugin, Task> call)
        {
            if (RunningForwarded.Value)
                throw new PluginHolderUnavailableException(resourceId, PluginHolderUnavailableReason.AlreadyForwarded);

            Replica? holder;
            Exception? failure;
            lock (gate)
            {
                holder = holders.GetValueOrDefault(resourceId)?.Replica;
                if (holder is not null && !ReferenceEquals(holder, caller)) forwarded.Add(resourceId);
                failure = FailNextForward;
                FailNextForward = null;
            }

            if (holder is null)
                throw new PluginHolderUnavailableException(resourceId, PluginHolderUnavailableReason.NoHolder);
            if (failure is not null) throw failure;

            RunningForwarded.Value = true;
            await call(holder.Plugin);
        }

        private sealed class BoardOwnership(LeaseBoard board, Replica replica) : CountingOwnership, IPluginConnectionOwnership
        {
            protected override Task<IPluginConnectionLease?> Acquire(string resourceId)
            {
                lock (board.gate)
                {
                    if (board.Closed
                        || board.holders.ContainsKey(resourceId)
                        || (board.reservations.TryGetValue(resourceId, out var reservedFor) && !ReferenceEquals(reservedFor, replica)))
                    {
                        return Task.FromResult<IPluginConnectionLease?>(null);
                    }

                    var lease = new BoardLease(board, resourceId, replica);
                    board.holders[resourceId] = lease;
                    board.reservations.Remove(resourceId);
                    return Task.FromResult<IPluginConnectionLease?>(lease);
                }
            }

            public Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken) =>
                board.ForwardAsync(replica, resourceId, plugin => plugin.SendDeviceCommandAsync(deviceSourceId, command, cancellationToken));

            public Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
                board.ForwardAsync(replica, resourceId, plugin => plugin.SendDeviceCommandAsync(deviceSourceId, commandName, payloadJson, cancellationToken));

            public Task TriggerResyncOnHolderAsync(string resourceId, CancellationToken cancellationToken) =>
                board.ForwardAsync(replica, resourceId, plugin => plugin.TriggerResyncAsync(cancellationToken));
        }

        private sealed class BoardLease(LeaseBoard board, string resourceId, Replica replica) : IPluginConnectionLease
        {
            private readonly CancellationTokenSource lost = new();

            public Replica Replica => replica;

            public string ResourceId => resourceId;

            public CancellationToken Lost => lost.Token;

            public void Lose() => lost.Cancel();

            public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult(board.Holds(resourceId, this));

            public ValueTask DisposeAsync()
            {
                lock (board.gate)
                {
                    if (board.Holds(resourceId, this))
                    {
                        board.holders.Remove(resourceId);
                    }
                }

                lost.Cancel();
                return ValueTask.CompletedTask;
            }
        }
    }
}
