using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.Nut.Protocol;

namespace Reeve.Plugins.Nut.Tests;

public sealed class NutPluginTests
{
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(50);

    private static Dictionary<string, string> Vars() => new()
    {
        ["ups.realpower"] = "267",
        ["ups.status"] = "OL",
        ["battery.charge"] = "100",
        ["output.voltage"] = "230",
    };

    [Fact]
    public async Task Leader_announces_and_publishes()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        using var host = new FakePluginHostServices().With<IPluginConnectionOwnership>(new SharedOwnership().ForReplica());
        await using var plugin = NewPlugin(fake, host);

        await plugin.StartAsync(CancellationToken.None);
        await Eventually(() => host.DeviceEventSink.CanonicalStateChanges.Count > 0, "a state is published");

        var descriptor = host.DeviceEventSink.Discovered.First().Should().BeOfType<DiscoveredSensorDevice>().Subject;
        descriptor.SourceId.Should().Be($"ups1@127.0.0.1:{fake.Port}");
        var state = host.DeviceEventSink.CanonicalStateChanges.First().State.Should().BeOfType<SensorDevice>().Subject;
        state.Power.Should().Be(267);
        await Eventually(() => plugin.GetHealth().Status == PluginHealthStatus.Healthy, "the leader is Healthy");
    }

    [Fact]
    public async Task Follower_never_connects()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        var shared = new SharedOwnership();
        using var hostA = new FakePluginHostServices().With<IPluginConnectionOwnership>(shared.ForReplica());
        using var hostB = new FakePluginHostServices().With<IPluginConnectionOwnership>(shared.ForReplica());
        await using var a = NewPlugin(fake, hostA);
        await using var b = NewPlugin(fake, hostB);

        await a.StartAsync(CancellationToken.None);
        await b.StartAsync(CancellationToken.None);
        await Eventually(() => hostA.DeviceEventSink.CanonicalStateChanges.Count + hostB.DeviceEventSink.CanonicalStateChanges.Count > 0,
            "one replica publishes");
        var attempts = shared.AcquireAttempts;
        await Eventually(() => shared.AcquireAttempts >= attempts + 3, "the follower retries the acquire");

        fake.ConnectionCount.Should().Be(1);
        var sinks = new[] { (hostA, a), (hostB, b) };
        sinks.Count(s => s.Item1.DeviceEventSink.Discovered.Count > 0).Should().Be(1);
        var follower = sinks.Single(s => s.Item1.DeviceEventSink.Discovered.Count == 0).Item2.GetHealth();
        follower.Status.Should().Be(PluginHealthStatus.Healthy);
        follower.Message.Should().Contain("follower");
    }

    [Fact]
    public async Task Other_error_code_is_retried_on_the_same_connection()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(fake, host);

        await plugin.StartAsync(CancellationToken.None);
        await Eventually(() => host.DeviceEventSink.CanonicalStateChanges.Count > 0, "a state is published");
        fake.NextVarError = "ACCESS-DENIED";
        await Eventually(() => fake.NextVarError is null, "the error reply is served");
        var published = host.DeviceEventSink.CanonicalStateChanges.Count;
        await Eventually(() => host.DeviceEventSink.CanonicalStateChanges.Count > published, "the next poll publishes");

        fake.ConnectionCount.Should().Be(1);
        host.DeviceEventSink.AvailabilityChanges.Should().NotContain(c => !c.Online);
    }

    [Fact]
    public async Task No_ownership_service_means_sole_owner()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(fake, host);

        await plugin.StartAsync(CancellationToken.None);

        await Eventually(() => host.DeviceEventSink.CanonicalStateChanges.Count > 0, "a state is published");
    }

    [Fact]
    public async Task Descriptor_is_reannounced_only_when_keys_change()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(fake, host);

        await plugin.StartAsync(CancellationToken.None);
        await Eventually(() => host.DeviceEventSink.CanonicalStateChanges.Count >= 3, "three polls publish");
        host.DeviceEventSink.Discovered.Should().HaveCount(1);

        fake.Mutate(u => u["ups1"]["output.current"] = "1.2");
        await Eventually(() => host.DeviceEventSink.CanonicalStateChanges.Any(s => ((SensorDevice)s.State).Current == 1.2),
            "the new variable is published");
        var published = host.DeviceEventSink.CanonicalStateChanges.Count;
        await Eventually(() => host.DeviceEventSink.CanonicalStateChanges.Count >= published + 3, "three more polls publish");

        host.DeviceEventSink.Discovered.Should().HaveCount(2);
        ((DiscoveredSensorDevice)host.DeviceEventSink.Discovered.Last()).Current.Should().NotBeNull();
    }

    [Fact]
    public async Task Stale_marks_offline_then_recovers()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        using var host = new FakePluginHostServices();
        var connections = new TrackingConnections();
        await using var plugin = NewPlugin(fake, host, connections: connections);
        var sourceId = $"ups1@127.0.0.1:{fake.Port}";

        await plugin.StartAsync(CancellationToken.None);
        await Eventually(() => host.DeviceEventSink.CanonicalStateChanges.Count > 0, "a state is published");
        fake.Stale = true;
        await Eventually(() => plugin.GetHealth().Status == PluginHealthStatus.Degraded, "stale data degrades");
        var polls = connections.VarRequests;
        await Eventually(() => connections.VarRequests >= polls + 3, "polling goes on while stale");

        host.DeviceEventSink.AvailabilityChanges.Count(c => c == new DeviceAvailabilityChange(sourceId, false)).Should().Be(1);
        fake.Stale = false;
        await Eventually(() => LastAvailability(host) == new DeviceAvailabilityChange(sourceId, true), "the device is back online");
        await Eventually(() => plugin.GetHealth().Status == PluginHealthStatus.Healthy, "a good reading heals");
        fake.ConnectionCount.Should().Be(1);
    }

    [Fact]
    public async Task Dropped_connection_reconnects_and_keeps_lease()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        var shared = new SharedOwnership();
        using var host = new FakePluginHostServices().With<IPluginConnectionOwnership>(shared.ForReplica());
        var connections = new TrackingConnections();
        await using var plugin = NewPlugin(fake, host, connections: connections);

        await plugin.StartAsync(CancellationToken.None);
        await Eventually(() => host.DeviceEventSink.CanonicalStateChanges.Count > 0, "a state is published");
        await fake.DropClientsAsync();
        await Eventually(() => host.DeviceEventSink.AvailabilityChanges.Any(c => !c.Online), "the drop marks offline");
        await Eventually(() => LastAvailability(host)?.Online == true, "the reconnect marks online");
        var published = host.DeviceEventSink.CanonicalStateChanges.Count;
        await Eventually(() => host.DeviceEventSink.CanonicalStateChanges.Count >= published + 3, "publishing resumes");

        fake.ConnectionCount.Should().Be(2);
        host.DeviceEventSink.AvailabilityChanges.Count(c => !c.Online).Should().Be(1);
        shared.ReleaseCount.Should().Be(0);
        connections.Open.Should().Be(1);
    }

    [Fact]
    public async Task Silent_server_times_out_and_reconnects()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        using var host = new FakePluginHostServices();
        var connections = new TrackingConnections();
        await using var plugin = NewPlugin(fake, host, connections: connections);
        plugin.RequestTimeout = TimeSpan.FromMilliseconds(200);

        await plugin.StartAsync(CancellationToken.None);
        await Eventually(() => host.DeviceEventSink.CanonicalStateChanges.Count > 0, "a state is published");
        fake.Silent = true;
        await Eventually(() => host.DeviceEventSink.AvailabilityChanges.Any(c => !c.Online), "the timeout marks offline");
        await Eventually(() => plugin.GetHealth().Status == PluginHealthStatus.Degraded, "no poll for 3 intervals degrades");
        await Eventually(() => connections.Opened >= 3, "it keeps reconnecting");

        connections.Open.Should().BeLessThanOrEqualTo(1);
    }

    [Fact]
    public async Task Lost_lease_stops_publishing_without_offline()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        var shared = new SharedOwnership();
        using var host = new FakePluginHostServices().With<IPluginConnectionOwnership>(shared.ForReplica());
        var connections = new TrackingConnections();
        await using var plugin = NewPlugin(fake, host, connections: connections);

        await plugin.StartAsync(CancellationToken.None);
        await Eventually(() => host.DeviceEventSink.CanonicalStateChanges.Count > 0, "a state is published");
        shared.TakeOver(plugin.Config!.LeaseResourceId);
        await Eventually(() => plugin.GetHealth().Message?.Contains("follower") == true, "the plugin steps down");
        var published = host.DeviceEventSink.CanonicalStateChanges.Count;
        var attempts = shared.AcquireAttempts;
        await Eventually(() => shared.AcquireAttempts >= attempts + 3, "the follower retries the acquire");

        host.DeviceEventSink.CanonicalStateChanges.Should().HaveCount(published);
        host.DeviceEventSink.AvailabilityChanges.Should().NotContain(c => !c.Online);
        connections.Open.Should().Be(0);
    }

    [Fact]
    public async Task Unknown_ups_at_start_is_NotConfigured()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(fake, host, upsName: "nope");

        await plugin.StartAsync(CancellationToken.None);

        await Eventually(() => plugin.GetHealth().Status == PluginHealthStatus.NotConfigured, "an unknown name is NotConfigured");
        plugin.GetHealth().Message.Should().Contain("nope").And.Contain("ups1");
        host.DeviceEventSink.Discovered.Should().BeEmpty();
    }

    [Fact]
    public async Task Ups_removed_later_is_Degraded()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        using var host = new FakePluginHostServices();
        var connections = new TrackingConnections();
        await using var plugin = NewPlugin(fake, host, connections: connections);

        await plugin.StartAsync(CancellationToken.None);
        await Eventually(() => host.DeviceEventSink.CanonicalStateChanges.Count > 0, "a state is published");
        fake.Mutate(u => u.Remove("ups1"));
        await Eventually(() => plugin.GetHealth().Status == PluginHealthStatus.Degraded, "a vanished UPS degrades");
        var opened = connections.Opened;
        await Eventually(() => connections.Opened >= opened + 2, "it keeps looking for the UPS");

        var health = plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.Degraded);
        health.Message.Should().Contain("ups1");
    }

    [Theory]
    [InlineData("80", null, null, new[] { "ups.realpower", "ups.load", "ups.realpower.nominal" }, false)]
    [InlineData("80", "40", null, new[] { "ups.realpower", "ups.realpower.nominal" }, true)]
    [InlineData("80", null, "900", new[] { "ups.realpower", "ups.load" }, false)]
    public async Task No_power_source_is_Degraded_without_power(
        string charge, string? load, string? nominalPowerWatts, string[] named, bool suggestsNominal)
    {
        var vars = new Dictionary<string, string> { ["battery.charge"] = charge };
        if (load is not null)
        {
            vars["ups.load"] = load;
        }

        await using var fake = new FakeUpsd(new() { ["ups1"] = vars });
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(fake, host, nominalPowerWatts: nominalPowerWatts);

        await plugin.StartAsync(CancellationToken.None);
        await Eventually(() => host.DeviceEventSink.CanonicalStateChanges.Count >= 2, "states are published");

        host.DeviceEventSink.CanonicalStateChanges.Should().NotBeEmpty().And.OnlyContain(s => ((SensorDevice)s.State).Power == null);
        ((SensorDevice)host.DeviceEventSink.CanonicalStateChanges.First().State).BatteryLevel.Should().Be(80);
        var health = plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.Degraded);
        var missingClause = health.Message!.Split(';')[0].Split(", so ")[0];
        foreach (var variable in named)
        {
            missingClause.Should().Contain(variable);
        }

        foreach (var present in new[] { "ups.load", "ups.realpower.nominal" }.Except(named))
        {
            missingClause.Should().NotContain(present);
        }

        if (suggestsNominal)
        {
            health.Message.Should().Contain("nominalPowerWatts");
        }
        else
        {
            health.Message.Should().NotContain("nominalPowerWatts");
        }
    }

    [Fact]
    public async Task Throwing_lease_probe_counts_as_lost()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        var ownership = new ThrowingProbeOwnership();
        using var host = new FakePluginHostServices().With<IPluginConnectionOwnership>(ownership);
        var connections = new TrackingConnections();
        await using var plugin = NewPlugin(fake, host, connections: connections);

        await plugin.StartAsync(CancellationToken.None);
        await Eventually(() => host.DeviceEventSink.CanonicalStateChanges.Count > 0, "a state is published");
        ownership.ProbeThrows = true;
        await Eventually(() => plugin.GetHealth().Message?.Contains("follower") == true, "the plugin steps down");
        var published = host.DeviceEventSink.CanonicalStateChanges.Count;
        var attempts = ownership.AcquireAttempts;
        await Eventually(() => ownership.AcquireAttempts >= attempts + 3, "the follower retries the acquire");

        host.DeviceEventSink.CanonicalStateChanges.Should().HaveCount(published);
        host.DeviceEventSink.AvailabilityChanges.Should().NotContain(c => !c.Online);
        connections.Open.Should().Be(0);
    }

    [Fact]
    public async Task Stop_releases_lease_and_closes_socket()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        var shared = new SharedOwnership();
        using var hostA = new FakePluginHostServices().With<IPluginConnectionOwnership>(shared.ForReplica());
        using var hostB = new FakePluginHostServices().With<IPluginConnectionOwnership>(shared.ForReplica());
        var connectionsA = new TrackingConnections();
        await using var a = NewPlugin(fake, hostA, connections: connectionsA);
        await using var b = NewPlugin(fake, hostB);

        await a.StartAsync(CancellationToken.None);
        await Eventually(() => hostA.DeviceEventSink.CanonicalStateChanges.Count > 0, "the first replica publishes");
        await b.StartAsync(CancellationToken.None);
        await Eventually(() => b.GetHealth().Message?.Contains("follower") == true, "the second replica follows");

        await a.StopAsync(CancellationToken.None);
        await Eventually(() => hostB.DeviceEventSink.CanonicalStateChanges.Count > 0, "the second replica takes over");

        connectionsA.Open.Should().Be(0);
        shared.ReleaseCount.Should().Be(1);
        hostA.DeviceEventSink.AvailabilityChanges.Should().NotContain(c => !c.Online);
    }

    [Fact]
    public async Task New_leader_that_cannot_connect_marks_offline_without_announcing()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        var shared = new SharedOwnership();
        using var hostA = new FakePluginHostServices().With<IPluginConnectionOwnership>(shared.ForReplica());
        using var hostB = new FakePluginHostServices().With<IPluginConnectionOwnership>(shared.ForReplica());
        await using var a = NewPlugin(fake, hostA);
        await using var b = NewPlugin(fake, hostB);
        var refused = 0;
        b.ConnectionFactory = (_, _) =>
        {
            Interlocked.Increment(ref refused);
            return Task.FromException<INutConnection>(new IOException("upsd refused the connection"));
        };
        var sourceId = $"ups1@127.0.0.1:{fake.Port}";

        await a.StartAsync(CancellationToken.None);
        await Eventually(() => hostA.DeviceEventSink.CanonicalStateChanges.Count > 0, "the first replica publishes");
        await b.StartAsync(CancellationToken.None);
        await a.StopAsync(CancellationToken.None);
        await Eventually(() => Volatile.Read(ref refused) >= 3, "the new leader keeps trying to connect");

        hostB.DeviceEventSink.AvailabilityChanges.Should().ContainSingle()
            .Which.Should().Be(new DeviceAvailabilityChange(sourceId, false));
        hostB.DeviceEventSink.Discovered.Should().BeEmpty();
        shared.ReleaseCount.Should().Be(1);
    }

    [Fact]
    public async Task A_replica_is_not_called_a_follower_before_any_acquire_has_answered()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        var ownership = new PendingOwnership();
        using var host = new FakePluginHostServices().With<IPluginConnectionOwnership>(ownership);
        await using var plugin = NewPlugin(fake, host);

        await plugin.StartAsync(CancellationToken.None);
        await ownership.Asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var whilePending = plugin.GetHealth();
        ownership.Answer.SetResult(null);
        await Eventually(() => plugin.GetHealth().Message == NutPlugin.FollowerNote, "a refused acquire makes a follower");

        whilePending.Status.Should().Be(PluginHealthStatus.Unknown);
        whilePending.Message.Should().NotBe(NutPlugin.FollowerNote);
    }

    [Fact]
    public async Task A_new_lease_term_does_not_inherit_the_previous_no_power_condition()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = new() { ["battery.charge"] = "80" } });
        var shared = new SharedOwnership();
        using var inner = new FakePluginHostServices().With<IPluginConnectionOwnership>(shared.ForReplica());
        var host = new ObservableHost(inner);
        await using var plugin = NewPlugin(fake, host);
        plugin.PollIntervalOverride = TimeSpan.FromSeconds(1);

        await plugin.StartAsync(CancellationToken.None);
        await Eventually(() => plugin.GetHealth().Message?.Contains("ups.realpower") == true, "no power degrades");
        shared.TakeOver(plugin.Config!.LeaseResourceId);
        await Eventually(() => plugin.GetHealth().Message == NutPlugin.FollowerNote, "the plugin steps down");
        plugin.ConnectionFactory = (_, _) => Task.FromException<INutConnection>(new IOException("upsd is away"));
        shared.Release(plugin.Config.LeaseResourceId);
        await Eventually(() => plugin.GetHealth().Message != NutPlugin.FollowerNote, "the plugin leads again");

        (plugin.GetHealth().Message ?? string.Empty).Should().NotContain("ups.realpower");
    }

    [Fact]
    public async Task No_power_warning_is_logged_again_in_a_new_lease_term()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = new() { ["battery.charge"] = "80" } });
        var shared = new SharedOwnership();
        using var inner = new FakePluginHostServices().With<IPluginConnectionOwnership>(shared.ForReplica());
        var host = new ObservableHost(inner);
        await using var plugin = NewPlugin(fake, host);
        int Warnings() => host.Log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("ups.realpower"));

        await plugin.StartAsync(CancellationToken.None);
        await Eventually(() => Warnings() == 1, "the first term warns");
        shared.TakeOver(plugin.Config!.LeaseResourceId);
        await Eventually(() => plugin.GetHealth().Message == NutPlugin.FollowerNote, "the plugin steps down");
        shared.Release(plugin.Config.LeaseResourceId);

        await Eventually(() => Warnings() == 2, "the second term warns again");
    }

    [Fact]
    public async Task A_host_that_refuses_readings_keeps_the_connection_and_the_device_online()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        using var inner = new FakePluginHostServices();
        var host = new ObservableHost(inner);
        var connections = new TrackingConnections();
        await using var plugin = NewPlugin(fake, host, connections: connections);

        await plugin.StartAsync(CancellationToken.None);
        await Eventually(() => inner.DeviceEventSink.CanonicalStateChanges.Count > 0, "a state is published");
        host.FailStatePublishing = true;
        await Eventually(() => host.FailedPublishes >= 3, "publishing keeps failing");
        host.FailStatePublishing = false;
        var published = inner.DeviceEventSink.CanonicalStateChanges.Count;
        await Eventually(() => inner.DeviceEventSink.CanonicalStateChanges.Count > published, "publishing resumes");

        fake.ConnectionCount.Should().Be(1);
        inner.DeviceEventSink.AvailabilityChanges.Should().NotContain(c => !c.Online);
        host.Log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("Publishing")).Should().Be(1);
        host.Log.Entries.Should().Contain(e => e.Level == LogLevel.Information && e.Message.Contains("works again"));
    }

    [Fact]
    public async Task A_restart_after_an_abandoned_stop_waits_for_the_stuck_worker()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        using var inner = new FakePluginHostServices();
        var host = new ObservableHost(inner);
        await using var plugin = NewPlugin(fake, host);
        plugin.StopTimeout = TimeSpan.FromMilliseconds(100);
        var stuck = new TaskCompletionSource<INutConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var inFactory = 0;
        var maxInFactory = 0;
        plugin.ConnectionFactory = async (c, ct) =>
        {
            var n = Interlocked.Increment(ref inFactory);
            InterlockedMax(ref maxInFactory, n);
            try
            {
                return Interlocked.Increment(ref calls) == 1
                    ? await stuck.Task
                    : await NutTcpConnection.ConnectAsync(c.ConnectHost, c.Port, plugin.RequestTimeout, ct);
            }
            finally
            {
                Interlocked.Decrement(ref inFactory);
            }
        };

        await plugin.StartAsync(CancellationToken.None);
        await Eventually(() => Volatile.Read(ref calls) == 1, "the worker is stuck connecting");
        await plugin.StopAsync(CancellationToken.None);
        await plugin.StartAsync(CancellationToken.None);
        await Task.Delay(300);
        Volatile.Read(ref calls).Should().Be(1);
        plugin.GetHealth().Message.Should().Be(NutPlugin.WaitingNote);

        plugin.StopTimeout = TimeSpan.FromSeconds(5);
        var stopping = System.Diagnostics.Stopwatch.StartNew();
        await plugin.StopAsync(CancellationToken.None);
        stopping.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
        await plugin.StartAsync(CancellationToken.None);
        await Task.Delay(200);
        Volatile.Read(ref calls).Should().Be(1);
        plugin.GetHealth().Message.Should().Be(NutPlugin.WaitingNote);

        stuck.SetException(new IOException("gave up"));
        await Eventually(() => inner.DeviceEventSink.CanonicalStateChanges.Count > 0, "the new worker publishes");

        Volatile.Read(ref maxInFactory).Should().Be(1);
        inner.DeviceEventSink.AvailabilityChanges.Should().NotContain(c => !c.Online);
        host.Log.Entries.Should().NotContain(e => e.Message.Contains("Reconnecting"), "a failure while stopping is the stop");
        host.Log.Entries.Count(e => e.Message.Contains("did not finish")).Should().Be(1);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task No_new_worker_starts_its_loop_while_an_earlier_one_is_unfinished(bool cancelledStop, bool letRunPark)
    {
        for (var i = 0; i < 5; i++)
        {
            await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
            using var host = new FakePluginHostServices();
            await using var plugin = NewPlugin(fake, host);
            plugin.StopTimeout = TimeSpan.FromMilliseconds(100);
            var factory = new StuckFirstFactory(plugin);

            await plugin.StartAsync(CancellationToken.None);
            await Eventually(() => factory.Calls == 1, "the first worker is stuck connecting");
            await plugin.StopAsync(CancellationToken.None);
            await plugin.StartAsync(CancellationToken.None);
            if (letRunPark)
            {
                await Task.Delay(100);
            }

            await plugin.StopAsync(cancelledStop ? new CancellationToken(true) : CancellationToken.None);
            await plugin.StartAsync(CancellationToken.None);
            await Task.Delay(200);

            factory.Calls.Should().Be(1, "the stuck worker is still unfinished");
            plugin.GetHealth().Message.Should().Be(NutPlugin.WaitingNote);
            factory.Release();
            await Eventually(() => host.DeviceEventSink.CanonicalStateChanges.Count > 0, "the latest run publishes");
            factory.MaxConcurrent.Should().Be(1);
        }
    }

    [Fact]
    public async Task A_run_cancelled_while_waiting_for_the_stuck_worker_leaves_the_state_to_the_next_run()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(fake, host);
        plugin.StopTimeout = TimeSpan.FromMilliseconds(100);
        var factory = new StuckFirstFactory(plugin);
        using var startCts = new CancellationTokenSource();

        await plugin.StartAsync(CancellationToken.None);
        await Eventually(() => factory.Calls == 1, "the first worker is stuck connecting");
        await plugin.StopAsync(CancellationToken.None);
        await plugin.StartAsync(startCts.Token);
        await startCts.CancelAsync();
        await Task.Delay(200);

        plugin.GetHealth().Message.Should().Be(NutPlugin.WaitingNote, "the cancelled run never began, so it resets nothing");
        factory.Release();
    }

    [Fact]
    public async Task A_replica_releasing_a_lost_lease_already_reports_itself_a_follower()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        var ownership = new SlowReleaseOwnership();
        using var host = new FakePluginHostServices().With<IPluginConnectionOwnership>(ownership);
        await using var plugin = NewPlugin(fake, host);

        await plugin.StartAsync(CancellationToken.None);
        await Eventually(() => host.DeviceEventSink.CanonicalStateChanges.Count > 0, "a state is published");
        ownership.Owned = false;
        await ownership.Releasing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var whileReleasing = plugin.GetHealth();
        ownership.Released.SetResult();

        whileReleasing.Message.Should().Be(NutPlugin.FollowerNote);
    }

    [Fact]
    public async Task A_zero_padded_address_connects()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars() });
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(fake, host, upsdHost: "127.000.000.001");

        await plugin.StartAsync(CancellationToken.None);

        await Eventually(() => host.DeviceEventSink.CanonicalStateChanges.Count > 0, "a state is published");
        host.DeviceEventSink.Discovered.Single().SourceId.Should().Be($"ups1@127.000.000.001:{fake.Port}");
    }

    [Fact]
    public async Task A_long_list_of_other_UPS_names_is_cut_short_in_the_health_message()
    {
        var upses = Enumerable.Range(0, 200).ToDictionary(i => $"ups-{i}-{new string('x', 200)}", _ => Vars());
        await using var fake = new FakeUpsd(upses);
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(fake, host, upsName: "nope");

        await plugin.StartAsync(CancellationToken.None);
        await Eventually(() => plugin.GetHealth().Status == PluginHealthStatus.NotConfigured, "an unknown name is NotConfigured");

        var message = plugin.GetHealth().Message!;
        message.Should().Contain("nope").And.Contain("ups-0-").And.Contain("more");
        message.Length.Should().BeLessThan(upses.Keys.Sum(k => k.Length) / 10);
    }

    [Fact]
    public void Reconnect_backoff_stays_within_the_maximum_and_keeps_its_spread_at_the_cap()
    {
        using var host = new FakePluginHostServices();
        var plugin = new NutPlugin(Guid.NewGuid(), new Dictionary<string, string> { ["host"] = "nut", ["upsName"] = "ups1" }, host)
        {
            ReconnectBackoffMin = TimeSpan.FromSeconds(2),
            ReconnectBackoffMax = TimeSpan.FromSeconds(60),
        };

        var atCap = Enumerable.Range(0, 200).Select(_ => plugin.Backoff(TimeSpan.FromHours(1))).ToList();

        atCap.Should().NotBeEmpty().And.OnlyContain(d => d <= plugin.ReconnectBackoffMax && d > TimeSpan.Zero);
        atCap.Distinct().Should().HaveCountGreaterThan(1);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    private static NutPlugin NewPlugin(
        FakeUpsd fake, IPluginHostServices host, string upsName = "ups1", TrackingConnections? connections = null,
        string? nominalPowerWatts = null, string upsdHost = "127.0.0.1")
    {
        var config = new Dictionary<string, string>
        {
            ["host"] = upsdHost,
            ["port"] = fake.Port.ToString(CultureInfo.InvariantCulture),
            ["upsName"] = upsName,
        };
        if (nominalPowerWatts is not null)
        {
            config["nominalPowerWatts"] = nominalPowerWatts;
        }

        var plugin = new NutPlugin(Guid.NewGuid(), config, host)
        {
            PollIntervalOverride = Fast,
            FollowerRetryInterval = Fast,
            ReconnectBackoffMin = Fast,
            ReconnectBackoffMax = Fast,
        };

        (connections ?? new TrackingConnections()).Attach(plugin);
        return plugin;
    }

    private static DeviceAvailabilityChange? LastAvailability(FakePluginHostServices host) =>
        host.DeviceEventSink.AvailabilityChanges.LastOrDefault();

    private static async Task Eventually(Func<bool> condition, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting until {what}.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class ThrowingProbeOwnership : IPluginConnectionOwnership
    {
        private int acquireAttempts;
        private volatile bool probeThrows;

        public bool ProbeThrows { get => probeThrows; set => probeThrows = value; }

        public int AcquireAttempts => Volatile.Read(ref acquireAttempts);

        public bool IsMultiReplica => true;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IPluginConnectionLease?>(
                Interlocked.Increment(ref acquireAttempts) == 1 ? new ProbeLease(this, resourceId) : null);

        private sealed class ProbeLease(ThrowingProbeOwnership owner, string resourceId) : IPluginConnectionLease
        {
            public string ResourceId => resourceId;

            public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) =>
                owner.ProbeThrows
                    ? Task.FromException<bool>(new InvalidOperationException("lock session lost"))
                    : Task.FromResult(true);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class StuckFirstFactory
    {
        private readonly TaskCompletionSource<INutConnection> stuck = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int calls;
        private int inside;
        private int maxConcurrent;

        public StuckFirstFactory(NutPlugin plugin) => plugin.ConnectionFactory = async (c, ct) =>
        {
            var n = Interlocked.Increment(ref inside);
            InterlockedMax(ref maxConcurrent, n);
            try
            {
                return Interlocked.Increment(ref calls) == 1
                    ? await stuck.Task
                    : await NutTcpConnection.ConnectAsync(c.ConnectHost, c.Port, plugin.RequestTimeout, ct);
            }
            finally
            {
                Interlocked.Decrement(ref inside);
            }
        };

        public int Calls => Volatile.Read(ref calls);

        public int MaxConcurrent => Volatile.Read(ref maxConcurrent);

        public void Release() => stuck.TrySetException(new IOException("gave up"));
    }

    private sealed class SlowReleaseOwnership : IPluginConnectionOwnership
    {
        private int calls;
        private volatile bool owned = true;

        public bool Owned { get => owned; set => owned = value; }

        public TaskCompletionSource Releasing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsMultiReplica => true;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IPluginConnectionLease?>(
                Interlocked.Increment(ref calls) == 1 ? new Lease(this, resourceId) : null);

        private sealed class Lease(SlowReleaseOwnership owner, string resourceId) : IPluginConnectionLease
        {
            public string ResourceId => resourceId;

            public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult(owner.Owned);

            public async ValueTask DisposeAsync()
            {
                owner.Releasing.TrySetResult();
                await owner.Released.Task;
            }
        }
    }

    private sealed class PendingOwnership : IPluginConnectionOwnership
    {
        private int calls;

        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<IPluginConnectionLease?> Answer { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsMultiReplica => true;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref calls) > 1)
            {
                return Task.FromResult<IPluginConnectionLease?>(null);
            }

            Asked.SetResult();
            return Answer.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class TrackingConnections
    {
        private int opened;
        private int disposed;
        private int varRequests;

        public int Opened => Volatile.Read(ref opened);

        public int Open => Opened - Volatile.Read(ref disposed);

        public int VarRequests => Volatile.Read(ref varRequests);

        public void Attach(NutPlugin plugin) => plugin.ConnectionFactory = async (config, ct) =>
        {
            var inner = await NutTcpConnection.ConnectAsync(config.ConnectHost, config.Port, plugin.RequestTimeout, ct);
            Interlocked.Increment(ref opened);
            return new Tracked(this, inner);
        };

        private sealed class Tracked(TrackingConnections owner, INutConnection inner) : INutConnection
        {
            private int closed;

            public Task<IReadOnlyList<string>> ListUpsAsync(CancellationToken ct) => inner.ListUpsAsync(ct);

            public Task<IReadOnlyDictionary<string, string>> ListVarsAsync(string upsName, CancellationToken ct)
            {
                Interlocked.Increment(ref owner.varRequests);
                return inner.ListVarsAsync(upsName, ct);
            }

            public async ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref closed, 1) == 0)
                {
                    Interlocked.Increment(ref owner.disposed);
                }

                await inner.DisposeAsync();
            }
        }
    }
}
