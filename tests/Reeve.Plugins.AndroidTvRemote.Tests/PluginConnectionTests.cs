using System.Security.Authentication;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.AndroidTvRemote.Pairing;
using Reeve.Plugins.AndroidTvRemote.Simulator;
using Reeve.Plugins.AndroidTvRemote.Tests.Support;
using Xunit;

namespace Reeve.Plugins.AndroidTvRemote.Tests;

public sealed class PluginConnectionTests
{
    [Fact]
    public async Task A_TV_that_goes_away_is_offline_and_online_again_when_it_is_back()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        tv.GoAway();
        await host.OnlineAsync(false);
        await Tv.UntilHealthAsync(plugin, h => h.Status == PluginHealthStatus.Degraded);
        var refused = () => plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Power(true), CancellationToken.None);
        await refused.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not sent*");
        tv.Start();
        await host.OnlineAsync(true);

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        host.Issues.OpenIssues.Should().BeEmpty();
    }

    private static readonly AndroidTvRemotePauses Distinct = new()
    {
        Probe = TimeSpan.FromHours(1000),
        Lease = TimeSpan.FromHours(100),
        FirstReconnect = TimeSpan.FromHours(1),
        LongestReconnect = TimeSpan.FromHours(3),
        NotWelcome = TimeSpan.FromHours(10),
        Steady = TimeSpan.FromMinutes(1),
    };

    private static async Task<TimeSpan> PauseOfAsync(ManualTimeProvider clock, double hours) =>
        (await clock.WhenArmedWithinAsync(TimeSpan.FromHours(hours), TimeSpan.FromHours(hours * 1.5))).Due;

    [Fact]
    public async Task A_TV_that_closes_at_once_is_asked_again_after_growing_pauses_or_a_resync_only()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        var clock = new ManualTimeProvider();
        var config = await Tv.ConfigAsync(tv);
        var before = tv.Connections;
        tv.ClosesWithoutAnAlert = true;
        await using var plugin = Tv.Plugin(host, tv, config, Distinct, clock: clock);
        await plugin.StartAsync(CancellationToken.None);

        var attempts = 1;
        foreach (var hours in new[] { 1, 2, 3, 3 })
        {
            var pause = await PauseOfAsync(clock, hours);
            tv.Connections.Should().Be(before + attempts++);
            clock.Advance(pause);
            await tv.UntilAsync(t => t.Connections == before + attempts, "the next attempt");
        }

        await PauseOfAsync(clock, 3);
        tv.ClosesWithoutAnAlert = false;
        await plugin.TriggerResyncAsync(CancellationToken.None);
        await host.OnlineAsync(true);
        host.Issues.OpenIssues.Should().BeEmpty();
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(60, 1)]
    public async Task A_connection_that_served_long_enough_starts_with_the_shortest_pause_again(int seconds, int hours)
    {
        await using var tv = new SimulatedTv { ClosesWithoutAnAlert = true };
        using var host = new ObservedHost();
        var clock = new ManualTimeProvider();
        await using var plugin = Tv.Plugin(host, tv, await Tv.ConfigAsync(tv), Distinct, clock: clock);
        await plugin.StartAsync(CancellationToken.None);
        await PauseOfAsync(clock, 1);
        tv.ClosesWithoutAnAlert = false;
        await plugin.TriggerResyncAsync(CancellationToken.None);
        await host.StateAsync(_ => true, "a state");
        var connections = tv.Connections;

        clock.Advance(TimeSpan.FromSeconds(seconds));
        tv.CloseRemotes();
        await PauseOfAsync(clock, hours);

        tv.Connections.Should().Be(connections);
        plugin.GetHealth().Message.Should().Contain("not connected");
    }

    [Fact]
    public async Task A_TV_that_forgot_Reeve_is_asked_again_after_the_long_pause()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        var clock = new ManualTimeProvider();
        await using var plugin = Tv.Plugin(host, tv, await Tv.ConfigAsync(tv, trusted: false), Distinct, clock: clock);
        await plugin.StartAsync(CancellationToken.None);

        var pause = await PauseOfAsync(clock, 10);
        await Tv.ConfigAsync(tv);
        clock.Advance(pause);

        await host.OnlineAsync(true);
    }

    [Theory]
    [InlineData("connection ends")]
    [InlineData("TV closes at once")]
    [InlineData("TV forgot Reeve")]
    [InlineData("state is not taken")]
    public async Task A_replica_that_lost_the_lease_unnoticed_does_not_report_the_TV_offline(string failure)
    {
        await using var tv = new SimulatedTv();
        var shared = new SharedOwnership();
        using var host = new ObservedHost();
        var clock = new ManualTimeProvider();
        var config = await Tv.ConfigAsync(tv, trusted: failure != "TV forgot Reeve");
        var connects = failure is "connection ends" or "state is not taken";
        tv.ClosesWithoutAnAlert = failure == "TV closes at once";
        if (!connects) tv.OnRemoteConnection = () => shared.Take(Tv.DeviceId);
        await using var plugin = Tv.Plugin(host.With<IPluginConnectionOwnership>(shared.ForReplica()), tv, config, Distinct, clock: clock);
        await plugin.StartAsync(CancellationToken.None);

        if (connects)
        {
            await host.StateAsync(s => s.AppId() is not null, "the first state");
            shared.Take(Tv.DeviceId);
        }

        if (failure == "connection ends") tv.CloseRemotes();
        if (failure == "state is not taken")
        {
            host.NextStateFailure = new InvalidOperationException("no database");
            await tv.SetVolumeAsync(30, false);
        }

        await PauseOfAsync(clock, 100);

        host.Recorded.AvailabilityChanges.Should().NotContain(a => !a.Online);
        host.Issues.OpenIssues.Should().BeEmpty();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Theory]
    [InlineData(new byte[] { 3, 0xFF, 0xFF, 0xFF })]
    [InlineData(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF })]
    [InlineData(new byte[] { 0xFF, 0xFF, 0xFF, 0x01 })]
    public async Task A_damaged_message_ends_the_connection_and_the_next_one_works(byte[] damaged)
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        await tv.SendRawAsync(damaged);
        await host.Signal.UntilAsync(
            () => host.Recorded.AvailabilityChanges.Select(a => a.Online).SequenceEqual([true, false, true]), "offline and online again");

        host.LogLines.Should().Contain(line => line.Contains("damaged message", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_message_of_a_kind_the_plugin_does_not_know_changes_nothing()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        await tv.TellAsync(TvBytes.Block(77, TvBytes.Text(1, "news")));
        await tv.TellAsync([]);
        await tv.SetVolumeAsync(30, false);
        await host.StateAsync(s => s.Volume == 50, "the volume");

        host.Recorded.AvailabilityChanges.Should().ContainSingle();
    }

    [Fact]
    public async Task Every_ping_is_answered_with_its_own_value()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        foreach (var value in new ulong[] { 1, 300, 0 })
        {
            await tv.TellAsync(SimulatedTv.PingMessage(value));
            await tv.UntilAsync(t => t.LastPong == value, $"the answer to ping {value}");
        }
    }

    [Fact]
    public async Task A_TV_that_falls_silent_is_offline()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        var clock = new ManualTimeProvider();
        await using var plugin = Tv.Plugin(host, tv, await Tv.ConfigAsync(tv), Distinct, clock: clock);
        await plugin.StartAsync(CancellationToken.None);
        await host.StateAsync(s => s.AppId() is not null, "the last thing the TV tells");

        clock.Advance(Tv.Links.Silence);
        await host.OnlineAsync(false);

        plugin.GetHealth().Message.Should().Contain("silent");
    }

    [Fact]
    public async Task Every_message_of_the_TV_starts_the_silence_limit_again()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        var clock = new ManualTimeProvider();
        await using var plugin = Tv.Plugin(host, tv, await Tv.ConfigAsync(tv), Distinct, clock: clock);
        await plugin.StartAsync(CancellationToken.None);
        await host.StateAsync(s => s.AppId() is not null, "the last thing the TV tells");

        foreach (var level in new[] { 12, 24, 36 })
        {
            clock.Advance(Tv.Links.Silence * 0.6);
            await tv.SetVolumeAsync(level, false);
            await host.StateAsync(s => s.Volume == level * 100 / 60, "the volume");
        }

        host.Recorded.AvailabilityChanges.Should().ContainSingle();
    }

    [Fact]
    public async Task A_TV_that_never_tells_its_state_is_not_online()
    {
        await using var tv = new SimulatedTv { SaysNothing = true };
        using var host = new ObservedHost();
        await using var plugin = Tv.Plugin(host, tv, await Tv.ConfigAsync(tv), Tv.Patient, links: Tv.Links with { Answer = TimeSpan.FromMilliseconds(50) });

        await plugin.StartAsync(CancellationToken.None);
        await host.OnlineAsync(false);

        plugin.GetHealth().Message.Should().Contain("does not tell its state");
        host.Recorded.CanonicalStateChanges.Should().BeEmpty();
        await tv.UntilAsync(t => t.OpenRemotes == 0, "the connection closed");
    }

    [Theory]
    [InlineData(SslProtocols.Tls12)]
    [InlineData(SslProtocols.Tls13)]
    public async Task A_TV_that_forgot_Reeve_raises_a_problem_with_the_repair_until_it_is_paired_again(SslProtocols protocol)
    {
        await using var tv = new SimulatedTv(new SimulatedTvOptions { Protocols = protocol });
        using var host = new ObservedHost();
        var config = await Tv.ConfigAsync(tv, trusted: false);
        await using var plugin = Tv.Plugin(host.With<ISettingsStoreAccess>(new SavedSettings(config)), tv, config);

        await plugin.StartAsync(CancellationToken.None);
        await Tv.UntilHealthAsync(plugin, h => h.Status == PluginHealthStatus.Unhealthy);
        var issue = host.Issues.AssertIssueRaised(AndroidTvRemotePlugin.PairingRefusedIssue);
        await Tv.ConfigAsync(tv);
        await host.OnlineAsync(true);

        issue.RepairFlowId.Should().Be(PairAgainFlow.FlowId);
        host.Issues.OpenIssues.Should().BeEmpty();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task Without_the_settings_permission_the_problem_points_to_editing_the_instance()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = Tv.Plugin(host, tv, await Tv.ConfigAsync(tv, trusted: false), Tv.Patient);

        await plugin.StartAsync(CancellationToken.None);
        await Tv.UntilHealthAsync(plugin, h => h.Status == PluginHealthStatus.Unhealthy);

        var issue = host.Issues.AssertIssueRaised(AndroidTvRemotePlugin.PairingRefusedIssue);
        issue.RepairFlowId.Should().BeNull();
        issue.FixHint.Should().Contain("Edit the instance");
    }

    [Fact]
    public async Task Another_TV_at_the_address_gets_no_command_and_is_not_called_a_lost_pairing()
    {
        await using var tv = new SimulatedTv();
        await using var other = new SimulatedTv(new SimulatedTvOptions { Identity = 1 });
        using var host = new ObservedHost();
        var config = await Tv.ConfigAsync(tv);
        await Tv.ConfigAsync(other);
        await using var plugin = Tv.Plugin(host, other, config, Tv.Patient);

        await plugin.StartAsync(CancellationToken.None);
        await host.OnlineAsync(false);

        plugin.GetHealth().Should().Match<PluginHealthReport>(h => h.Status == PluginHealthStatus.Degraded && h.Message!.Contains("not the TV"));
        host.Issues.OpenIssues.Should().BeEmpty();
        other.AnsweredFeatures.Should().BeNull();
    }

    [Fact]
    public async Task A_state_Reeve_does_not_take_marks_the_TV_offline_and_connects_again()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost { NextStateFailure = new InvalidOperationException("no database") };
        await using var plugin = Tv.Plugin(host, tv, await Tv.ConfigAsync(tv));

        await plugin.StartAsync(CancellationToken.None);
        await host.StateAsync(_ => true, "a state");

        host.Recorded.AvailabilityChanges.Select(a => a.Online).Should().Equal(true, false, true);
    }

    [Fact]
    public async Task A_resync_declares_and_publishes_the_TV_again()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv, pauses: Tv.Patient);
        var published = host.Recorded.CanonicalStateChanges.Count;

        await plugin.TriggerResyncAsync(CancellationToken.None);

        await host.Signal.UntilAsync(() => host.Recorded.CanonicalStateChanges.Count > published, "the state again");
        host.Recorded.CapabilityChanges.Should().HaveCountGreaterThan(1);
    }

    [Fact]
    public async Task Only_the_holder_connects_and_the_other_replica_forwards_to_it()
    {
        await using var tv = new SimulatedTv();
        var shared = new SharedOwnership();
        using var firstHost = new ObservedHost();
        using var secondHost = new ObservedHost();
        var (firstOwnership, secondOwnership) = (shared.ForReplica(), shared.ForReplica());
        var config = await Tv.ConfigAsync(tv);
        await using var first = Tv.Plugin(firstHost.With<IPluginConnectionOwnership>(firstOwnership), tv, config);
        await using var second = Tv.Plugin(secondHost.With<IPluginConnectionOwnership>(secondOwnership), tv, config);
        (firstOwnership.Plugin, secondOwnership.Plugin) = (first, second);
        await first.StartAsync(CancellationToken.None);
        await firstHost.OnlineAsync(true);
        await second.StartAsync(CancellationToken.None);
        await Tv.UntilHealthAsync(second, _ => secondOwnership.AcquireAttempts > 3);

        await second.SendDeviceCommandAsync(Tv.DeviceId, Tv.Mute(true), CancellationToken.None);
        await second.SendDeviceCommandAsync(Tv.DeviceId, "sendKey", """{"sendKey":"home"}""", CancellationToken.None);

        await tv.UntilAsync(t => t.Keys.Count == 2, "both keys");
        tv.OpenRemotes.Should().Be(1);
        second.GetHealth().Should().Match<PluginHealthReport>(h => h.Status == PluginHealthStatus.Healthy && h.Message!.Contains("Another replica"));
        secondHost.Recorded.AvailabilityChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_replica_takes_over_when_the_holder_stops()
    {
        await using var tv = new SimulatedTv();
        var shared = new SharedOwnership();
        using var firstHost = new ObservedHost();
        using var secondHost = new ObservedHost();
        var config = await Tv.ConfigAsync(tv);
        await using var first = Tv.Plugin(firstHost.With<IPluginConnectionOwnership>(shared.ForReplica()), tv, config);
        await using var second = Tv.Plugin(secondHost.With<IPluginConnectionOwnership>(shared.ForReplica()), tv, config);
        await first.StartAsync(CancellationToken.None);
        await firstHost.OnlineAsync(true);
        await second.StartAsync(CancellationToken.None);

        await first.StopAsync(CancellationToken.None);
        await secondHost.OnlineAsync(true);

        firstHost.Recorded.AvailabilityChanges.Should().NotContain(a => !a.Online);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_lost_lease_closes_the_connection_without_reporting_the_TV_offline(bool signalled)
    {
        await using var tv = new SimulatedTv();
        var shared = new SharedOwnership();
        using var host = new ObservedHost();
        await using var plugin = Tv.Plugin(
            host.With<IPluginConnectionOwnership>(shared.ForReplica()), tv, await Tv.ConfigAsync(tv), Tv.Quick with { Lease = TimeSpan.FromHours(1) });
        await plugin.StartAsync(CancellationToken.None);
        await host.OnlineAsync(true);

        if (signalled) shared.Fence(Tv.DeviceId);
        else shared.Take(Tv.DeviceId);
        await tv.UntilAsync(t => t.OpenRemotes == 0, "the connection closed");
        await Tv.UntilHealthAsync(plugin, h => h.Message!.Contains("Another replica", StringComparison.Ordinal));

        host.Recorded.AvailabilityChanges.Should().ContainSingle();
    }

    [Fact]
    public async Task A_failed_request_for_the_lease_is_repeated()
    {
        await using var tv = new SimulatedTv();
        var shared = new SharedOwnership { AcquireFailure = new InvalidOperationException("no database") };
        using var host = new ObservedHost();
        await using var plugin = Tv.Plugin(host.With<IPluginConnectionOwnership>(shared.ForReplica()), tv, await Tv.ConfigAsync(tv));

        await plugin.StartAsync(CancellationToken.None);

        await host.OnlineAsync(true);
    }

    [Fact]
    public async Task A_replica_that_takes_over_uses_the_pairing_saved_since_it_started()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        var saved = await Tv.ConfigAsync(tv);
        var started = new Dictionary<string, string>(saved) { [AndroidTvRemoteSettings.CertificateKey] = Protocol.ClientCertificate.Create() };
        host.With<ISettingsStoreAccess>(new SavedSettings(saved)).With<IPluginConnectionOwnership>(new SharedOwnership().ForReplica());
        await using var plugin = Tv.Plugin(host, tv, started, Tv.Patient);

        await plugin.StartAsync(CancellationToken.None);
        await host.OnlineAsync(true);

        host.Issues.OpenIssues.Should().BeEmpty();
    }

    [Fact]
    public async Task Settings_that_cannot_be_read_leave_the_pairing_of_the_start()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        var config = await Tv.ConfigAsync(tv);
        host.With<ISettingsStoreAccess>(new SavedSettings(config) { ReadFailure = new InvalidOperationException("no database") });
        await using var plugin = Tv.Plugin(host, tv, config);

        await plugin.StartAsync(CancellationToken.None);

        await host.OnlineAsync(true);
    }

    [Theory]
    [InlineData("host", "", "address")]
    [InlineData("host", "two words", "address")]
    [InlineData("host", "192.0.2.020", "ambiguous")]
    [InlineData("host", "192.0.2", "ambiguous")]
    [InlineData("host", "224.0.0.251", "multicast")]
    [InlineData("host", "ff02::fb", "multicast")]
    [InlineData("host", "[2001:db8::1]", "address")]
    [InlineData("deviceId", "", "identity")]
    [InlineData("tvFingerprint", "", "identity")]
    [InlineData("certificate", "", "pairing")]
    [InlineData("certificate", "c2VjcmV0", "pairing")]
    [InlineData("apps", "Radio", "Line 1")]
    [InlineData("apps", "Radio = com.example.radio\nRADIO = com.example.other", "Line 2")]
    [InlineData("apps", "Radio = https://a.example com.example.radio", "Line 1")]
    [InlineData("apps", "= com.example.radio", "Line 1")]
    public async Task A_wrong_setting_is_reported_without_its_value_and_nothing_connects(string key, string value, string named)
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        var config = await Tv.ConfigAsync(tv);
        var before = tv.Connections;
        config[key] = value;
        await using var plugin = Tv.Plugin(host, tv, config);

        await plugin.StartAsync(CancellationToken.None);
        await plugin.TriggerResyncAsync(CancellationToken.None);

        plugin.GetHealth().Should().Match<PluginHealthReport>(h => h.Status == PluginHealthStatus.NotConfigured && h.Message!.Contains(named));
        if (key == "certificate" && value.Length > 0) plugin.GetHealth().Message.Should().NotContain(value);
        tv.Connections.Should().Be(before);
    }
}
