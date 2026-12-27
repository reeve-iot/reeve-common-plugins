using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.Meross.Tests;

public sealed class LifecycleTests
{
    private const string OtherUuid = "99990000000000000000aabbccddeeff";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Never = TimeSpan.FromHours(1);

    [Fact]
    public async Task The_device_is_asked_at_the_address_the_owner_typed()
    {
        await using var rig = await Rig.StartedAsync("mss310r");

        rig.Device.Addresses.Should().OnlyContain(address => address == new Uri("http://192.0.2.20/config"));
        rig.Device.ContentTypes.Should().OnlyContain(type => type == "application/json");
    }

    [Fact]
    public async Task A_wrong_key_is_reported_without_repeating_it()
    {
        var rig = new Rig("mss310r", key: "not-the-key");
        await using var _ = rig;

        await rig.Plugin.StartAsync(CancellationToken.None);
        await rig.Eventually(() => rig.Plugin.GetHealth().Status == PluginHealthStatus.Degraded
            && rig.Plugin.GetHealth().Message!.Contains("key"), "the key is reported as rejected");

        rig.Plugin.GetHealth().Message.Should().NotContain("not-the-key");
        rig.Sink.Discovered.Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_that_needs_encryption_is_refused_with_the_reason()
    {
        var rig = new Rig("mss110-encrypted");
        await using var _ = rig;

        await rig.Plugin.StartAsync(CancellationToken.None);
        await rig.Eventually(() => rig.Plugin.GetHealth().Message?.Contains("encrypted") == true, "the refusal is reported");

        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        rig.Sink.Discovered.Should().BeEmpty();
    }

    [Theory]
    [InlineData("em06")]
    [InlineData("mts960")]
    public async Task A_device_type_without_a_supported_function_is_refused_by_name(string fixture)
    {
        var rig = new Rig(fixture);
        await using var _ = rig;

        await rig.Plugin.StartAsync(CancellationToken.None);
        await rig.Eventually(() => rig.Plugin.GetHealth().Message?.Contains(fixture) == true, "the device type is named");

        rig.Sink.Discovered.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_the_http_permission_the_plugin_names_it()
    {
        var rig = new Rig("mss310r", grantHttp: false);
        await using var _ = rig;

        await rig.Plugin.StartAsync(CancellationToken.None);

        var health = rig.Plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().Contain("http.outbound");
    }

    [Fact]
    public async Task A_wrong_configuration_is_reported_instead_of_thrown()
    {
        using var host = new FakePluginHostServices();
        await using var plugin = new MerossPlugin(Guid.NewGuid(), new Dictionary<string, string> { ["Host"] = "http://x/y" }, host);

        await plugin.StartAsync(CancellationToken.None);

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.NotConfigured);
    }

    [Fact]
    public async Task A_device_that_stops_answering_goes_offline_and_comes_back()
    {
        await using var rig = await Rig.StartedAsync("mss310r");

        rig.Device.Unreachable = true;
        await rig.Eventually(() => rig.Sink.AvailabilityChanges.Any(change => change is { DeviceSourceId: Rig.Root, Online: false }),
            "the plug is reported unavailable");
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);

        var published = rig.Sink.CanonicalStateChanges.Count;
        rig.Device.Unreachable = false;
        await rig.Eventually(() => rig.Sink.CanonicalStateChanges.Count > published, "the plug is published again");
        await rig.Eventually(() => rig.Plugin.GetHealth().Status == PluginHealthStatus.Healthy, "the plugin is healthy again");

        rig.State<OutletDevice>().Online.Should().BeTrue();
        rig.Sink.Discovered.Should().ContainSingle();
    }

    [Fact]
    public async Task A_reply_the_device_cut_off_degrades_the_plugin_with_the_reason()
    {
        var rig = new Rig("msh300") { Device = { CutRepliesAt = 900 } };
        await using var _ = rig;

        await rig.Plugin.StartAsync(CancellationToken.None);

        await rig.Eventually(() => rig.Plugin.GetHealth().Message?.Contains("cut off") == true, "the cut reply is reported");
    }

    [Fact]
    public async Task A_command_before_the_first_answer_is_refused()
    {
        var rig = new Rig("mss310r") { Device = { Unreachable = true } };
        await using var _ = rig;
        await rig.Plugin.StartAsync(CancellationToken.None);

        var act = () => rig.SendAsync(DeviceCommandValue.Toggle("outlet.channels[1].isOn", false), DeviceType.Outlet);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_command_the_device_cannot_be_reached_for_fails()
    {
        await using var rig = await Rig.StartedAsync("mss310r");
        rig.Device.Unreachable = true;

        var act = () => rig.SendAsync(DeviceCommandValue.Toggle("outlet.channels[1].isOn", false), DeviceType.Outlet);

        await act.Should().ThrowAsync<Exception>().WithMessage("*could not be reached*");
    }

    [Fact]
    public async Task A_resync_announces_the_device_again()
    {
        await using var rig = await Rig.StartedAsync("mss310r");

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);

        await rig.Eventually(() => rig.Sink.Discovered.Count == 2, "the plug is announced again");
    }

    [Fact]
    public async Task Only_the_replica_that_holds_the_lease_asks_the_device()
    {
        var shared = new SharedOwnership();
        var leader = new Rig("mss310r", ownership: shared.ForReplica());
        var follower = new Rig("mss310r", ownership: shared.ForReplica());
        await using var a = leader;
        await using var b = follower;

        await leader.Plugin.StartAsync(CancellationToken.None);
        await leader.Eventually(() => leader.Sink.CanonicalStateChanges.Count > 0, "the leader publishes");
        await follower.Plugin.StartAsync(CancellationToken.None);
        var attempts = shared.AcquireAttempts;
        await follower.Eventually(() => shared.AcquireAttempts >= attempts + 3, "the follower retries the lease");

        follower.Device.Requests.Should().BeEmpty();
        var health = follower.Plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.Healthy);
        health.Message.Should().Contain("follower");
    }

    [Fact]
    public async Task A_replica_that_loses_the_lease_stops_asking_and_does_not_mark_the_device_offline()
    {
        var shared = new SharedOwnership();
        var rig = new Rig("mss310r", ownership: shared.ForReplica());
        await using var _ = rig;
        await rig.StartAsync();

        shared.TakeOver("192.0.2.20");
        await rig.Eventually(() => !rig.Plugin.IsLeader, "the replica steps down");
        var asked = rig.Device.Requests.Count;
        var attempts = shared.AcquireAttempts;
        await rig.Eventually(() => shared.AcquireAttempts >= attempts + 3, "the replica retries the lease");

        rig.Device.Requests.Count.Should().Be(asked);
        rig.Sink.AvailabilityChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task A_replica_that_failed_and_then_lost_the_device_to_a_peer_is_a_healthy_follower()
    {
        var shared = new SharedOwnership();
        var rig = new Rig("mss310r", ownership: shared.ForReplica());
        await using var _ = rig;
        await rig.StartAsync();

        rig.Device.Unreachable = true;
        await rig.Eventually(() => rig.Plugin.GetHealth().Status == PluginHealthStatus.Degraded, "the failure is reported");
        shared.TakeOver("192.0.2.20");

        await rig.Eventually(() => rig.Plugin.GetHealth().Message?.Contains("follower") == true, "the replica follows");
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task One_missed_answer_does_not_take_the_device_offline()
    {
        var shared = new SharedOwnership();
        var rig = new Rig("mss310r", ownership: shared.ForReplica());
        await using var _ = rig;
        await rig.StartAsync();
        var published = rig.Sink.CanonicalStateChanges.Count;

        rig.Device.FailNext(1);
        await rig.Eventually(() => rig.Device.MissedAnswers == 1, "an answer is missed");
        await rig.Eventually(() => rig.Sink.CanonicalStateChanges.Count >= published + 3, "the plug is polled again");

        rig.Sink.AvailabilityChanges.Should().BeEmpty();
        shared.ReleaseCount.Should().Be(0);
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task Another_device_at_the_address_is_refused_and_the_known_device_is_kept()
    {
        await using var rig = await Rig.StartedAsync("mss310r");

        rig.Device.ReplaceDevice(OtherUuid);
        await rig.Eventually(() => rig.Sink.AvailabilityChanges.Any(change => change is { DeviceSourceId: Rig.Root, Online: false }), "the plug goes offline");

        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        rig.Plugin.GetHealth().Message.Should().Contain("Another Meross device");
        rig.Sink.Removed.Should().BeEmpty();
        rig.Sink.Discovered.Should().ContainSingle();

        rig.Device.ReplaceDevice(MerossSimulator.Uuid);
        await rig.Eventually(() => rig.Plugin.GetHealth().Status == PluginHealthStatus.Healthy, "the known device is back");
    }

    [Fact]
    public async Task A_failed_release_of_the_lease_does_not_leave_the_replica_polling_without_one()
    {
        var shared = new SharedOwnership { FailReleases = true };
        var rig = new Rig("mss310r", ownership: shared.ForReplica());
        await using var _ = rig;
        await rig.StartAsync();

        shared.TakeOver("192.0.2.20");
        var attempts = shared.AcquireAttempts;
        await rig.Eventually(() => shared.AcquireAttempts >= attempts + 2, "the replica retries the lease");
        var asked = rig.Device.Requests.Count;
        attempts = shared.AcquireAttempts;
        await rig.Eventually(() => shared.AcquireAttempts >= attempts + 3, "the replica retries the lease again");

        rig.Plugin.IsLeader.Should().BeFalse();
        rig.Device.Requests.Count.Should().Be(asked);
    }

    [Fact]
    public async Task A_failed_release_of_the_lease_after_an_outage_does_not_end_the_polling()
    {
        var shared = new SharedOwnership { FailReleases = true };
        var rig = new Rig("mss310r", ownership: shared.ForReplica());
        await using var _ = rig;
        await rig.StartAsync();

        rig.Device.Unreachable = true;
        await rig.Eventually(() => shared.ReleaseCount == 1, "the lease is given up");
        rig.Device.Unreachable = false;

        await rig.Eventually(() => rig.Plugin.GetHealth().Status == PluginHealthStatus.Healthy, "the plug is polled again");
    }

    [Fact]
    public async Task A_command_on_a_replica_without_the_lease_runs_on_the_holder()
    {
        var shared = new SharedOwnership();
        var leader = new Rig("mss310r", ownership: shared.ForReplica());
        var follower = new Rig("mss310r", ownership: shared.ForReplica());
        await using var a = leader;
        await using var b = follower;
        await leader.StartAsync();
        shared.Holder = leader.Plugin.SendDeviceCommandAsync;
        await follower.Plugin.StartAsync(CancellationToken.None);
        await follower.Eventually(() => follower.Plugin.GetHealth().Status == PluginHealthStatus.Healthy, "the replica follows");

        await follower.SendAsync(DeviceCommandValue.Toggle("outlet.channels[1].isOn", false), DeviceType.Outlet);

        leader.Device.Sets.Should().ContainSingle();
        follower.Device.Requests.Should().BeEmpty();
        leader.State<OutletDevice>().Channels.Single().IsOn.Should().BeFalse();
    }

    [Fact]
    public async Task A_command_no_replica_can_run_fails_as_not_executed()
    {
        var shared = new SharedOwnership();
        shared.TakeOver("192.0.2.20");
        var rig = new Rig("mss310r", ownership: shared.ForReplica());
        await using var _ = rig;
        await rig.Plugin.StartAsync(CancellationToken.None);

        var act = () => rig.SendAsync(DeviceCommandValue.Toggle("outlet.channels[1].isOn", false), DeviceType.Outlet);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*NOT executed*");
    }

    [Fact]
    public async Task Stopping_ends_a_command_the_device_does_not_answer()
    {
        await using var rig = await Rig.StartedAsync("mss310r");
        rig.Device.HoldRequestsTo("Appliance.Control.ToggleX");
        var command = rig.SendAsync(DeviceCommandValue.Toggle("outlet.channels[1].isOn", false), DeviceType.Outlet);
        await rig.Device.Held.WaitAsync(Patience);

        await rig.Plugin.StopAsync(CancellationToken.None).WaitAsync(Patience);

        var act = () => command.WaitAsync(Patience);
        await act.Should().ThrowAsync<TimeoutException>().WithMessage("*may have been carried out*");
    }

    [Fact]
    public async Task A_command_after_the_stop_is_refused()
    {
        await using var rig = await Rig.StartedAsync("mss310r");
        await rig.Plugin.StopAsync(CancellationToken.None);

        var act = () => rig.SendAsync(DeviceCommandValue.Toggle("outlet.channels[1].isOn", false), DeviceType.Outlet);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*stopped*");
    }

    [Fact]
    public async Task Stopping_during_a_poll_releases_the_lease_and_the_plugin_starts_again()
    {
        var shared = new SharedOwnership();
        var rig = new Rig("mss310r", ownership: shared.ForReplica());
        await using var _ = rig;
        rig.Device.HoldRequestsTo("Appliance.System.All");
        await rig.Plugin.StartAsync(CancellationToken.None);
        await rig.Device.Held.WaitAsync(Patience);

        await rig.Plugin.StopAsync(CancellationToken.None).WaitAsync(Patience);

        shared.ReleaseCount.Should().Be(1);
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Unknown);

        rig.Device.SilentTo = null;
        await rig.StartAsync();
        rig.State<OutletDevice>().Online.Should().BeTrue();
    }

    [Fact]
    public async Task A_command_the_device_does_not_answer_in_time_may_have_been_carried_out()
    {
        var rig = new Rig("mss310r") { Plugin = { RequestTimeout = TimeSpan.FromMilliseconds(200) } };
        await using var _ = rig;
        await rig.StartAsync();
        rig.Device.HoldRequestsTo("Appliance.Control.ToggleX");

        var act = () => rig.SendAsync(DeviceCommandValue.Toggle("outlet.channels[1].isOn", false), DeviceType.Outlet);

        await act.Should().ThrowAsync<TimeoutException>().WithMessage("*may have been carried out*");
    }

    [Fact]
    public async Task A_command_that_went_out_succeeds_when_the_state_cannot_be_read_back()
    {
        await using var rig = await Rig.StartedAsync("mss310r");
        using var caller = new CancellationTokenSource();
        rig.Device.Arriving = name =>
        {
            if (name == "Appliance.System.All" && rig.Device.Sets.Any())
            {
                caller.Cancel();
            }
        };

        await rig.Plugin.SendDeviceCommandAsync(
            Rig.Root,
            DeviceCommand.Single(DeviceType.Outlet, DeviceCommandValue.Toggle("outlet.channels[1].isOn", false)),
            caller.Token);

        rig.Device.Sets.Should().ContainSingle();
    }

    [Fact]
    public async Task A_command_is_not_sent_to_another_device_that_took_the_address()
    {
        var rig = new Rig("mss310r", pollInterval: Never);
        await using var _ = rig;
        await rig.StartAsync();
        rig.Device.ReplaceDevice(OtherUuid);

        var act = () => rig.SendAsync(DeviceCommandValue.Toggle("outlet.channels[1].isOn", false), DeviceType.Outlet);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Another Meross device*not sent*");
        rig.Device.Sets.Should().BeEmpty();
        await rig.Eventually(() => rig.Sink.AvailabilityChanges.Any(change => change is { DeviceSourceId: Rig.Root, Online: false }), "the plug goes offline");
        rig.Plugin.GetHealth().Message.Should().Contain("Another Meross device");
    }

    [Fact]
    public async Task An_address_that_changes_hands_after_the_check_fails_the_command()
    {
        var rig = new Rig("mss310r", pollInterval: Never);
        await using var _ = rig;
        await rig.StartAsync();
        rig.Device.Answered = name =>
        {
            if (name == "Appliance.System.All")
            {
                rig.Device.ReplaceDevice(OtherUuid);
            }
        };

        var act = () => rig.SendAsync(DeviceCommandValue.Toggle("outlet.channels[1].isOn", false), DeviceType.Outlet);

        await act.Should().ThrowAsync<TimeoutException>().WithMessage("*Another Meross device*");
        await rig.Eventually(() => rig.Plugin.GetHealth().Status == PluginHealthStatus.Degraded, "the other device is reported");
    }

    [Fact]
    public async Task Readings_of_another_device_are_not_published()
    {
        await using var rig = await Rig.StartedAsync("mss310r");
        rig.Device.Answered = name =>
        {
            if (name == "Appliance.System.All")
            {
                rig.Device.Change((_, replies) => replies["Appliance.Control.Electricity"]["electricity"]!["power"] = 999000);
                rig.Device.ReplaceDevice(OtherUuid);
            }
        };

        await rig.Eventually(() => rig.Sink.AvailabilityChanges.Any(change => change is { DeviceSourceId: Rig.Root, Online: false }), "the plug goes offline");

        rig.Sink.CanonicalStateChanges.Should().OnlyContain(change => ((OutletDevice)change.State).Power!.Power != 999);
    }

    [Fact]
    public async Task A_connection_that_breaks_after_the_command_says_it_may_have_been_carried_out()
    {
        await using var rig = await Rig.StartedAsync("mss310r");
        rig.Device.ResetAfter = "Appliance.Control.ToggleX";

        var act = () => rig.SendAsync(DeviceCommandValue.Toggle("outlet.channels[1].isOn", false), DeviceType.Outlet);

        await act.Should().ThrowAsync<TimeoutException>().WithMessage("*may have been carried out*");
    }

    [Fact]
    public async Task A_command_the_device_refuses_was_not_carried_out()
    {
        await using var rig = await Rig.StartedAsync("mss310r");
        rig.Device.Refuses = "Appliance.Control.ToggleX";

        var act = () => rig.SendAsync(DeviceCommandValue.Toggle("outlet.channels[1].isOn", false), DeviceType.Outlet);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*error code*not carried out*");
    }

    [Fact]
    public async Task Misses_with_an_answered_command_between_them_do_not_take_the_device_offline()
    {
        var rig = new Rig("mss310r", pollInterval: Never) { Plugin = { RetryBaseDelay = Never } };
        await using var _ = rig;
        await rig.StartAsync();

        rig.Device.FailNext(1);
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await rig.Eventually(() => rig.Plugin.GetHealth().Status == PluginHealthStatus.Degraded, "the first miss is reported");
        await rig.SendAsync(DeviceCommandValue.Toggle("outlet.channels[1].isOn", false), DeviceType.Outlet);

        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        rig.Plugin.ConsecutiveFailures.Should().Be(0);
    }

    [Fact]
    public async Task A_restart_after_the_device_was_replaced_starts_from_nothing()
    {
        await using var rig = await Rig.StartedAsync("mss310-toggle");
        rig.State<OutletDevice>().Power!.Energy.Should().Be(468);
        await rig.Plugin.StopAsync(CancellationToken.None);

        rig.Device.ReplaceDevice(OtherUuid);
        rig.Device.Change((_, replies) => replies["Appliance.Control.ConsumptionX"]["consumptionx"]!.AsArray()
            .MaxBy(entry => entry!["time"]!.GetValue<long>())!["value"] = 7);
        await rig.StartAsync();

        rig.State<OutletDevice>($"meross:{OtherUuid}").Power!.Energy.Should().Be(7);
        rig.Sink.Removed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_command_answered_with_a_rejected_key_was_not_carried_out()
    {
        await using var rig = await Rig.StartedAsync("mss310r");
        rig.Device.RejectsKeyFor = "Appliance.Control.ToggleX";

        var act = () => rig.SendAsync(DeviceCommandValue.Toggle("outlet.channels[1].isOn", false), DeviceType.Outlet);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*key*not carried out*");
        rig.Device.Sets.Should().BeEmpty();
    }

    [Fact]
    public async Task Stopping_before_the_command_goes_out_says_it_was_not_sent()
    {
        var rig = new Rig("mss310r", pollInterval: Never);
        await using var _ = rig;
        await rig.StartAsync();
        rig.Device.HoldRequestsTo("Appliance.System.All");
        var command = rig.SendAsync(DeviceCommandValue.Toggle("outlet.channels[1].isOn", false), DeviceType.Outlet);
        await rig.Device.Held.WaitAsync(Patience);

        await rig.Plugin.StopAsync(CancellationToken.None).WaitAsync(Patience);

        var act = () => command.WaitAsync(Patience);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not sent*");
        rig.Device.Sets.Should().BeEmpty();
    }

    [Fact]
    public async Task A_message_reads_as_sentences()
    {
        await using var rig = await Rig.StartedAsync("mss310r");
        rig.Device.Unreachable = true;

        var act = () => rig.SendAsync(DeviceCommandValue.Toggle("outlet.channels[1].isOn", false), DeviceType.Outlet);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*No route to host. The command was not sent.");
    }

    [Fact]
    public async Task A_command_after_a_failed_first_announcement_is_not_sent_to_another_device()
    {
        var rig = new Rig("mss310r", pollInterval: Never) { Plugin = { RetryBaseDelay = Never }, Events = { FailAnnouncements = true } };
        await using var _ = rig;
        await rig.Plugin.StartAsync(CancellationToken.None);
        await rig.Eventually(() => rig.Plugin.GetHealth().Status == PluginHealthStatus.Degraded, "the announcement failed");
        rig.Device.ReplaceDevice(OtherUuid);

        var act = () => rig.SendAsync(DeviceCommandValue.Toggle("outlet.channels[1].isOn", false), DeviceType.Outlet);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Another Meross device*");
        rig.Device.Sets.Should().BeEmpty();
    }
}
