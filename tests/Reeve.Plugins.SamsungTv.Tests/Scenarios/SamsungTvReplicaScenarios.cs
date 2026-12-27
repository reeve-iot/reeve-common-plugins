using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Xunit;
using static Reeve.Plugins.SamsungTv.Scenarios.SamsungTvTestHost;

namespace Reeve.Plugins.SamsungTv.Scenarios;

public abstract class SamsungTvReplicaScenarios(ISimulatedTv tv)
{
    private const string DeviceId = "uuid:6a1c2f0e-5b1d-4c3a-9d2e-0123456789ab";

    private static readonly TimeSpan Forever = TimeSpan.FromHours(1);

    private static Task PressAsync(SamsungTvPlugin plugin, string payload, CancellationToken ct = default) =>
        plugin.SendDeviceCommandAsync(DeviceId, "sendKey", payload, ct);

    private static async Task StartAsync(SamsungTvPlugin plugin)
    {
        await plugin.StartAndPollAsync();
        await plugin.RefreshAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Stopping_ends_a_running_sendKey_and_leaves_no_connection_and_no_lease()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        var shared = new SharedOwnership();
        var replica = shared.ForReplica();
        using var host = Host(replica);
        var plugin = Plugin(tv, config, host, betweenKeys: Forever);
        await StartAsync(plugin);
        var acquired = replica.AcquireAttempts;
        var keys = PressAsync(plugin, """{"sendKey":{"keys":["KEY_1","KEY_2"]}}""");
        await tv.KeysAsync(1);
        var opened = await tv.ConnectionsAsync();

        await plugin.DisposeAsync();

        await FluentActions.Awaiting(() => keys).Should().ThrowAsync<InvalidOperationException>().WithMessage("*was stopped*");
        await FluentActions.Awaiting(() => PressAsync(plugin, """{"sendKey":{"key":"KEY_3"}}""")).Should().ThrowAsync<InvalidOperationException>();
        var state = await tv.StateWhenAsync("idle", 0);
        state["clients"]!.AsArray().Should().BeEmpty();
        state["connections"]!.GetValue<int>().Should().Be(opened);
        (await tv.KeysAsync(1)).Should().Equal("Click:KEY_1");
        shared.IsHeld(DeviceId).Should().BeFalse();
        replica.AcquireAttempts.Should().Be(acquired);
    }

    [Fact]
    public async Task Stopping_ends_a_running_switch_off_of_a_Frame_TV_and_the_lease_stays_released()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("frame", true)));
        var config = await PairAsync(tv);
        var shared = new SharedOwnership();
        var replica = shared.ForReplica();
        using var host = Host(replica);
        var plugin = Plugin(tv, config, host, betweenKeys: Forever);
        await StartAsync(plugin);
        var acquired = replica.AcquireAttempts;
        var off = plugin.SendDeviceCommandAsync(
            DeviceId, Command(Reeve.Contracts.Devices.Canonical.DeviceCommandValue.Toggle("mediaplayer.isOn", false)), CancellationToken.None);
        await tv.KeysAsync(1);

        await plugin.StopAsync(CancellationToken.None);

        await FluentActions.Awaiting(() => off).Should().ThrowAsync<InvalidOperationException>().WithMessage("*was stopped*");
        (await tv.StateWhenAsync("idle", 0))["clients"]!.AsArray().Should().BeEmpty();
        shared.IsHeld(DeviceId).Should().BeFalse();
        replica.AcquireAttempts.Should().Be(acquired);
        await plugin.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_lost_lease_or_a_probe_that_throws_closes_the_connection_and_reports_no_outage(bool probeThrows)
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        var shared = new SharedOwnership();
        using var host = Host(shared.ForReplica());
        await using var plugin = Plugin(tv, config, host);
        await StartAsync(plugin);

        if (probeThrows) shared.StoreFailure = new TimeoutException("The lease store does not answer.");
        else shared.GiveToAnotherReplica(DeviceId);
        await plugin.RefreshAsync(CancellationToken.None);

        (await tv.StateWhenAsync("idle", 0))["clients"]!.AsArray().Should().BeEmpty();
        plugin.HoldsLease.Should().BeFalse();
        shared.IsHeld(DeviceId).Should().Be(!probeThrows);
        host.DeviceEventSink.AvailabilityChanges.Should().OnlyContain(a => a.Online);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_refusal_is_forgotten_with_the_lease_so_the_replica_reports_healthy()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        config["token"] = "forgotten";
        await tv.SetAsync(Settings(("pairing", "deny")));
        var shared = new SharedOwnership();
        using var host = Host(shared.ForReplica());
        await using var plugin = Plugin(tv, config, host);
        await StartAsync(plugin);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);

        shared.GiveToAnotherReplica(DeviceId);
        await plugin.RefreshAsync(CancellationToken.None);

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_command_that_waited_while_the_lease_was_lost_runs_on_the_new_holder()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        var shared = new SharedOwnership();
        var first = shared.ForReplica();
        var second = shared.ForReplica();
        using var firstHost = Host(first);
        using var secondHost = Host(second);
        await using var loser = Plugin(tv, config, firstHost, betweenKeys: Forever);
        await using var winner = Plugin(tv, config, secondHost);
        first.Plugin = loser;
        second.Plugin = winner;
        await StartAsync(loser);
        using var giveUp = new CancellationTokenSource();
        var running = PressAsync(loser, """{"sendKey":{"keys":["KEY_1","KEY_2"]}}""", giveUp.Token);
        await tv.KeysAsync(1);
        var probe = loser.RefreshAsync(CancellationToken.None);
        var waiting = PressAsync(loser, """{"sendKey":{"key":"KEY_3"}}""");
        shared.Expire(DeviceId);
        await StartAsync(winner);

        await giveUp.CancelAsync();
        await FluentActions.Awaiting(() => running).Should().ThrowAsync<OperationCanceledException>();
        await probe;
        await waiting;

        shared.HolderCalls.Should().Be(1);
        (await tv.KeysAsync(2)).Should().Equal("Click:KEY_1", "Click:KEY_3");
        loser.HoldsLease.Should().BeFalse();
    }

    [Fact]
    public async Task A_replica_that_takes_over_uses_the_token_the_last_holder_saved()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        config["token"] = "forgotten";
        var shared = new SharedOwnership();
        var store = new RecordingSettingsStore(config);
        using var holderHost = Host(shared.ForReplica(), store);
        using var followerHost = Host(shared.ForReplica(), store);
        await using var holder = Plugin(tv, config, holderHost);
        await using var follower = Plugin(tv, config, followerHost);
        await StartAsync(holder);
        await StartAsync(follower);
        store.Saved!["token"].Should().NotBe("forgotten");

        await tv.SetAsync(Settings(("pairing", "deny")));
        await holder.StopAsync(CancellationToken.None);
        await follower.RefreshAsync(CancellationToken.None);

        LastState(followerHost).IsOn.Should().BeTrue();
        follower.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        var client = (await tv.StateWhenAsync("keys", 0))["clients"]!.AsArray().Last()!;
        client["token"]!.GetValue<string>().Should().Be(store.Saved["token"]);
    }

    [Fact]
    public async Task A_configuration_that_was_edited_to_another_TV_gives_neither_its_token_away_nor_loses_it()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        config["token"] = "forgotten";
        var edited = new Dictionary<string, string>(config) { ["deviceId"] = "uuid:another", ["token"] = "token-of-another" };
        var store = new RecordingSettingsStore(edited);
        using var host = Host(new SharedOwnership().ForReplica(), store);
        await using var plugin = Plugin(tv, config, host);

        await StartAsync(plugin);

        var client = (await tv.StateAsync())["clients"]!.AsArray().Should().ContainSingle().Subject!;
        client["token"]!.GetValue<string>().Should().Be("forgotten");
        store.Saved.Should().BeNull();
    }

    [Fact]
    public async Task A_resync_that_reaches_a_replica_without_the_TV_runs_on_the_holder()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        var shared = new SharedOwnership();
        var first = shared.ForReplica();
        var second = shared.ForReplica();
        using var holderHost = Host(first);
        using var followerHost = Host(second);
        await using var holder = Plugin(tv, config, holderHost);
        await using var follower = Plugin(tv, config, followerHost);
        first.Plugin = holder;
        second.Plugin = follower;
        await StartAsync(holder);
        await StartAsync(follower);
        await tv.SetAsync(Settings(("volume", 42)));

        await follower.TriggerResyncAsync(CancellationToken.None);

        LastState(holderHost).Volume.Should().Be(42);
        followerHost.DeviceEventSink.CanonicalStateChanges.Should().BeEmpty();
    }
}
