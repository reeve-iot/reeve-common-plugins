using AwesomeAssertions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;
using static Reeve.Plugins.HomeKitController.Model.HapCharacteristicType;

namespace Reeve.Plugins.HomeKitController.Tests;

public sealed class HomeKitControllerPluginTests : IAsyncDisposable
{
    private const string LampId = "homekit:aabbccddeeff:2:10";
    private const string MotionId = "homekit:aabbccddeeff:3:sensor";
    private static readonly HapCharacteristicId LampOn = new(2, 11);
    private static readonly HapCharacteristicId Motion = new(3, 11);

    private readonly List<HomeKitControllerPlugin> plugins = [];
    private readonly List<TestHost> hosts = [];
    private readonly FakeConnector connector = new();
    private TimeSpan pollInterval = TimeSpan.FromHours(1);

    private static HapAccessory Lamp() => Hap.Accessory(2, "Lamp", Hap.Service(2, 10, HapServiceType.Lightbulb,
        Hap.Char(2, 11, On, false, "bool"),
        Hap.Char(2, 12, Brightness, 40, "int", "pr,pw,ev", 0, 100, 1)));

    private static HapAccessory MotionSensor() => Hap.Accessory(3, "Hall", Hap.Service(3, 10, HapServiceType.MotionSensor,
        Hap.Char(3, 11, MotionDetected, false, "bool", "pr,ev")));

    private static FakeSession Bridge() => new([Lamp(), MotionSensor()]);

    private TestHost Host(bool grantStorage = true, FakeOwnership? ownership = null)
    {
        var host = new TestHost(grantStorage, ownership);
        hosts.Add(host);
        return host;
    }

    private static readonly Guid Instance = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private HomeKitControllerPlugin Plugin(TestHost host, string address = "192.0.2.40", Guid? instance = null)
    {
        var plugin = new HomeKitControllerPlugin(instance ?? Instance, new Dictionary<string, string> { ["Host"] = address, ["Port"] = "51826" }, host)
        {
            Connector = connector,
            EndpointResolver = new FakeResolver(),
            FollowerRetryInterval = TimeSpan.FromMilliseconds(5),
            UnpairedRetryInterval = TimeSpan.FromMilliseconds(5),
            RejectedRetryInterval = TimeSpan.FromMilliseconds(5),
            LeaseProbeInterval = TimeSpan.FromMilliseconds(5),
            PollIntervalOverride = pollInterval,
            Backoff = _ => TimeSpan.FromMilliseconds(5),
        };
        plugins.Add(plugin);
        return plugin;
    }

    private static HomeKitPairingStore Store(TestHost host, Guid? instance = null) => new(host.Storage, instance ?? Instance);

    private static Task PairedAsync(TestHost host) =>
        Store(host).SaveAsync(FakeConnector.Pairing, CancellationToken.None);

    private async Task<(HomeKitControllerPlugin Plugin, FakeSession Session)> ConnectedAsync(
        TestHost host, Action<HomeKitControllerPlugin>? configure = null)
    {
        await PairedAsync(host);
        var session = Bridge();
        connector.Sessions.Enqueue(() => session);
        var plugin = Plugin(host);
        configure?.Invoke(plugin);
        await plugin.StartAsync(CancellationToken.None);
        await host.Changed.UntilAsync(() => host.Sink.CanonicalStateChanges.Count >= 2, "The first state of both devices");
        return (plugin, session);
    }

    private static Task<ConfigFlowResult> RunAsync(
        HomeKitControllerPlugin plugin, TestHost host, string actionId, Dictionary<string, object?> answers, CancellationToken cancellationToken = default)
    {
        var flow = plugin.InstanceActionFlows.Single(candidate => candidate.ActionId == actionId);
        return flow.SubmitAsync(flow.StartStep.Id, answers, new InstanceActionContext
        {
            FlowId = "flow",
            UserId = Guid.NewGuid(),
            PluginInstanceId = Guid.NewGuid(),
            ActionId = actionId,
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
            HostServices = host,
        }, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var plugin in plugins)
        {
            await plugin.StopAsync(CancellationToken.None);
            await plugin.DisposeAsync();
        }

        foreach (var host in hosts)
        {
            host.Dispose();
        }
    }

    [Theory]
    [InlineData("http://192.0.2.40")]
    [InlineData("192.168.01.5")]
    [InlineData("")]
    public async Task An_unusable_address_is_reported_as_not_configured_and_nothing_starts(string address)
    {
        var host = Host();
        var plugin = Plugin(host, address);

        await plugin.StartAsync(CancellationToken.None);

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.NotConfigured);
        connector.Connects.Count.Should().Be(0);
    }

    [Fact]
    public async Task Without_the_storage_permission_the_plugin_names_it_and_refuses_to_pair()
    {
        var host = Host(grantStorage: false);
        var plugin = Plugin(host);
        await plugin.StartAsync(CancellationToken.None);

        var result = await RunAsync(plugin, host, "pair", new() { ["SetupCode"] = "031-45-154" });

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.NotConfigured);
        plugin.GetHealth().Message.Should().Contain("storage permission");
        result.Should().BeOfType<ConfigFlowResult.Error>();
        connector.SetupCodes.Should().BeEmpty();
    }

    [Fact]
    public async Task Pairing_with_the_setup_code_stores_the_keys_and_brings_the_devices_in()
    {
        var host = Host();
        var session = Bridge();
        connector.Sessions.Enqueue(() => session);
        var plugin = Plugin(host);
        await plugin.StartAsync(CancellationToken.None);

        var result = await RunAsync(plugin, host, "pair", new() { ["SetupCode"] = "03145154" });
        await host.Changed.UntilAsync(() => host.Sink.CanonicalStateChanges.Count >= 2, "The first state of both devices");

        result.Should().BeOfType<ConfigFlowResult.Finish>();
        connector.SetupCodes.Should().Equal("031-45-154");
        (await Store(host).LoadAsync(CancellationToken.None)).Should().BeEquivalentTo(FakeConnector.Pairing);
        host.Sink.Discovered.Select(device => device.SourceId).Should().BeEquivalentTo(LampId, MotionId);
        session.Subscribed.Should().Contain([LampOn, Motion]);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        host.Audit.AssertEntry("HomeKitAccessoryPaired");
    }

    [Theory]
    [InlineData("1234")]
    [InlineData("031-45-15a")]
    [InlineData("")]
    public async Task A_setup_code_of_the_wrong_shape_is_asked_for_again_without_contacting_the_accessory(string code)
    {
        var host = Host();
        var plugin = Plugin(host);

        var result = await RunAsync(plugin, host, "pair", new() { ["SetupCode"] = code });

        result.Should().BeOfType<ConfigFlowResult.Retry>();
        connector.SetupCodes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_setup_code_the_accessory_rejects_is_asked_for_again_and_nothing_is_stored()
    {
        var host = Host();
        var plugin = Plugin(host);
        connector.PairFailure = new HapPairingException(HapPairingError.Authentication, "rejected");

        var result = await RunAsync(plugin, host, "pair", new() { ["SetupCode"] = "031-45-154" });

        result.Should().BeOfType<ConfigFlowResult.Retry>();
        (await Store(host).LoadAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task An_accessory_that_is_paired_elsewhere_ends_the_flow_with_what_to_do()
    {
        var host = Host();
        var plugin = Plugin(host);
        connector.PairFailure = new HapPairingException(HapPairingError.Unavailable, "The accessory is already paired with another controller.");

        var result = await RunAsync(plugin, host, "pair", new() { ["SetupCode"] = "031-45-154" });

        result.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("already paired with another controller");
        (await Store(host).LoadAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task An_instance_that_is_already_paired_refuses_to_pair_again()
    {
        var host = Host();
        await PairedAsync(host);
        var plugin = Plugin(host);

        var result = await RunAsync(plugin, host, "pair", new() { ["SetupCode"] = "031-45-154" });

        result.Should().BeOfType<ConfigFlowResult.Error>();
        connector.SetupCodes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pushed_change_publishes_only_the_device_it_belongs_to()
    {
        var host = Host();
        var (_, session) = await ConnectedAsync(host);
        host.Sink.Reset();

        session.Push(Motion, HapValue.Of(true));
        await host.Changed.UntilAsync(() => host.Sink.CanonicalStateChanges.Count > 0, "The state after the event");

        host.Sink.CanonicalStateChanges.Should().ContainSingle()
            .Which.State.Should().BeOfType<SensorDevice>().Which.MotionDetected.Should().BeTrue();
    }

    [Fact]
    public async Task A_poll_publishes_a_change_that_no_event_announced_and_stays_silent_otherwise()
    {
        pollInterval = TimeSpan.FromMilliseconds(5);
        var host = Host();
        var (_, session) = await ConnectedAsync(host);
        host.Sink.Reset();
        var reads = session.Reads.Count;

        await session.Reads.CountAsync(reads + 2, "Two polls");
        host.Sink.CanonicalStateChanges.Should().BeEmpty();

        session.Values[new HapCharacteristicId(2, 12)] = HapValue.Of(90d);
        await host.Changed.UntilAsync(() => host.Sink.CanonicalStateChanges.Count > 0, "The state after the poll");

        host.Sink.CanonicalStateChanges.Should().ContainSingle()
            .Which.State.Should().BeOfType<LightDevice>().Which.Brightness.Should().Be(90);
    }

    [Fact]
    public async Task A_command_is_written_to_the_accessory_and_published_as_the_new_state()
    {
        var host = Host();
        var (plugin, session) = await ConnectedAsync(host);

        await plugin.SendDeviceCommandAsync(LampId, DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true)), CancellationToken.None);

        session.Writes.Should().Equal(new HapWrite(LampOn, HapValue.Of(true)));
        host.States<LightDevice>().Last().IsOn.Should().BeTrue();
    }

    [Fact]
    public async Task A_write_the_accessory_refuses_fails_the_command_and_leaves_the_state_alone()
    {
        var host = Host();
        var (plugin, session) = await ConnectedAsync(host);
        session.WriteFailure = new HapCharacteristicException(-70402, "The accessory could not reach the device behind it.");
        host.Sink.Reset();

        var act = () => plugin.SendDeviceCommandAsync(LampId, DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true)), CancellationToken.None);

        await act.Should().ThrowAsync<HapCharacteristicException>();
        host.Sink.CanonicalStateChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task A_command_for_a_device_the_accessory_does_not_have_is_refused()
    {
        var host = Host();
        var (plugin, session) = await ConnectedAsync(host);

        var act = () => plugin.SendDeviceCommandAsync("homekit:aabbccddeeff:9:10", DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true)), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        session.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_broken_connection_marks_every_device_unavailable_and_a_reconnect_publishes_them_again()
    {
        var host = Host();
        var (plugin, session) = await ConnectedAsync(host);
        var second = Bridge();
        second.Values[LampOn] = HapValue.Of(true);
        connector.Sessions.Enqueue(() => second);
        host.Sink.Reset();

        session.Break();
        await host.Changed.UntilAsync(() => host.States<LightDevice>().Any(), "The state after the reconnect");

        host.Sink.AvailabilityChanges.Select(change => (change.DeviceSourceId, change.Online)).Should().BeEquivalentTo(new[]
        {
            (LampId, false),
            (MotionId, false),
        });
        host.States<LightDevice>().Last().Should().Match<LightDevice>(light => light.IsOn && light.Online);
        host.Sink.Discovered.Should().BeEmpty();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_device_that_left_the_bridge_is_removed_after_the_reconnect()
    {
        var host = Host();
        var (_, session) = await ConnectedAsync(host);
        connector.Sessions.Enqueue(() => new FakeSession([Lamp()]));

        session.Break();
        await host.Changed.UntilAsync(() => host.Sink.Removed.Count > 0, "The removal");

        host.Sink.Removed.Should().Equal(MotionId);
    }

    [Fact]
    public async Task An_accessory_that_rejects_the_stored_pairing_is_unhealthy_and_the_keys_stay()
    {
        var host = Host();
        await PairedAsync(host);
        connector.Always = () => throw new HapPairingException(HapPairingError.Authentication, "rejected");
        var plugin = Plugin(host);

        await plugin.StartAsync(CancellationToken.None);
        await connector.Connects.CountAsync(2, "A second connection attempt");

        var health = plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.Unhealthy);
        health.Message.Should().Contain("Unpair");
        (await Store(host).LoadAsync(CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_replica_without_the_lease_stays_healthy_and_hands_commands_to_the_holder()
    {
        var ownership = new FakeOwnership { Grant = false };
        var host = Host(ownership: ownership);
        await PairedAsync(host);
        var plugin = Plugin(host);
        var command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true));

        await plugin.StartAsync(CancellationToken.None);
        await ownership.Attempts.CountAsync(2, "A second lease attempt");
        await plugin.SendDeviceCommandAsync(LampId, command, CancellationToken.None);

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        connector.Connects.Count.Should().Be(0);
        ownership.Forwarded.Should().Equal(("192.0.2.40", LampId, command));
    }

    [Fact]
    public async Task Losing_the_lease_closes_the_connection_without_marking_the_devices_offline()
    {
        var ownership = new FakeOwnership();
        var host = Host(ownership: ownership);
        var (_, session) = await ConnectedAsync(host);
        ownership.Grant = false;

        ownership.Owned = false;
        await session.Disposed.CountAsync(1, "The closing of the connection");
        await ownership.Attempts.CountAsync(ownership.Attempts.Count + 1, "The next lease attempt");

        host.Sink.AvailabilityChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task Unpairing_tells_the_accessory_deletes_the_keys_and_removes_the_devices()
    {
        var host = Host();
        var (plugin, _) = await ConnectedAsync(host);
        var removal = Bridge();
        connector.Sessions.Enqueue(() => removal);

        var result = await RunAsync(plugin, host, "unpair", []);
        await host.Changed.UntilAsync(() => host.Sink.Removed.Count == 2, "The removal of both devices");

        result.Should().BeOfType<ConfigFlowResult.Finish>();
        removal.RemovedPairings.Should().Equal(FakeConnector.Pairing.ControllerPairingId);
        (await Store(host).LoadAsync(CancellationToken.None)).Should().BeNull();
        host.Sink.Removed.Should().BeEquivalentTo(LampId, MotionId);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.NotConfigured);
    }

    [Fact]
    public async Task Deleting_the_instance_ends_the_connection_and_then_withdraws_the_pairing()
    {
        var host = Host();
        var (plugin, session) = await ConnectedAsync(host);
        var removal = Bridge();
        var connectionsLeft = -1;
        connector.Sessions.Enqueue(() =>
        {
            connectionsLeft = 1 - session.Disposed.Count;
            return removal;
        });
        var notice = plugin.DescribeInstanceRemoval();

        await plugin.OnInstanceRemovingAsync(CancellationToken.None);
        await plugin.OnInstanceRemovingAsync(CancellationToken.None);

        notice.Should().Contain("192.0.2.40");
        connectionsLeft.Should().Be(0);
        removal.RemovedPairings.Should().Equal(FakeConnector.Pairing.ControllerPairingId);
        (await Store(host).LoadAsync(CancellationToken.None)).Should().BeNull();
        plugin.DescribeInstanceRemoval().Should().BeNull();
    }

    [Fact]
    public async Task Deleting_the_instance_of_an_unreachable_accessory_fails_and_keeps_the_key_for_another_attempt()
    {
        var host = Host();
        await PairedAsync(host);
        var plugin = Plugin(host);

        var act = () => plugin.OnInstanceRemovingAsync(CancellationToken.None);

        await act.Should().ThrowAsync<HapProtocolException>();
        (await Store(host).LoadAsync(CancellationToken.None)).Should().NotBeNull();
        var removal = Bridge();
        connector.Sessions.Enqueue(() => removal);
        await act.Should().NotThrowAsync();
        removal.RemovedPairings.Should().ContainSingle();
    }

    [Fact]
    public async Task Deleting_an_unpaired_instance_opens_no_connection()
    {
        var plugin = Plugin(Host());

        await plugin.OnInstanceRemovingAsync(CancellationToken.None);

        connector.Connects.Count.Should().Be(0);
        plugin.DescribeInstanceRemoval().Should().BeNull();
    }

    [Fact]
    public async Task Stopping_the_instance_keeps_the_pairing()
    {
        var host = Host();
        var (plugin, session) = await ConnectedAsync(host);

        await plugin.StopAsync(CancellationToken.None);

        session.RemovedPairings.Should().BeEmpty();
        (await Store(host).LoadAsync(CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task Unpairing_an_unreachable_accessory_changes_nothing_unless_forget_is_ticked()
    {
        var host = Host();
        await PairedAsync(host);
        var plugin = Plugin(host);
        var store = Store(host);

        var refused = await RunAsync(plugin, host, "unpair", []);
        var kept = await store.LoadAsync(CancellationToken.None);
        var forgotten = await RunAsync(plugin, host, "unpair", new() { ["Forget"] = "true" });

        refused.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("Forget");
        kept.Should().NotBeNull();
        forgotten.Should().BeOfType<ConfigFlowResult.Finish>();
        (await store.LoadAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Each_instance_keeps_the_pairing_of_its_own_accessory()
    {
        var host = Host();
        var other = Guid.Parse("99999999-2222-3333-4444-555555555555");
        var bridge = FakeConnector.Pairing with { AccessoryPairingId = "11:22:33:44:55:66", ControllerPairingId = "controller-2" };
        await PairedAsync(host);
        await Store(host, other).SaveAsync(bridge, CancellationToken.None);

        (await Store(host).LoadAsync(CancellationToken.None)).Should().BeEquivalentTo(FakeConnector.Pairing);
        await Store(host).DeleteAsync(CancellationToken.None);
        (await Store(host, other).LoadAsync(CancellationToken.None)).Should().BeEquivalentTo(bridge);
    }

    [Fact]
    public async Task A_second_instance_pairs_although_the_first_is_paired()
    {
        var host = Host();
        await PairedAsync(host);
        var second = Plugin(host, "192.0.2.41", Guid.Parse("99999999-2222-3333-4444-555555555555"));

        var result = await RunAsync(second, host, "pair", new() { ["SetupCode"] = "031-45-154" });

        result.Should().BeOfType<ConfigFlowResult.Finish>();
    }

    [Fact]
    public async Task The_pairing_keys_are_stored_as_sensitive()
    {
        var host = Host();
        await PairedAsync(host);

        host.Objects.Keys.Should().ContainSingle().Which.Should().Match(key => host.Objects.GetSensitiveFlag(key) == true);
    }

    [Fact]
    public async Task Closing_the_dialog_after_the_accessory_paired_still_keeps_the_keys()
    {
        var host = Host();
        var plugin = Plugin(host);
        using var dialog = new CancellationTokenSource();
        connector.Paired = dialog.Cancel;

        await RunAsync(plugin, host, "pair", new() { ["SetupCode"] = "031-45-154" }, dialog.Token);

        (await Store(host).LoadAsync(CancellationToken.None)).Should().BeEquivalentTo(FakeConnector.Pairing);
    }

    [Fact]
    public async Task Keys_that_cannot_be_stored_end_the_pairing_with_what_to_do_about_the_accessory()
    {
        var host = Host();
        host.Storage = Substitute.For<IObjectStorage>();
        host.Storage.GetBytesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<byte[]?>(null));
        host.Storage.PutBytesAsync(Arg.Any<string>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<PutOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask, Task.FromException(new IOException("disk full")));

        var result = await RunAsync(Plugin(host), host, "pair", new() { ["SetupCode"] = "031-45-154" });

        result.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("disk full").And.Contain("Unpair");
    }

    [Fact]
    public async Task Neither_the_setup_code_nor_the_keys_reach_the_log()
    {
        var host = Host();
        connector.Sessions.Enqueue(() => throw new HapProtocolException("The accessory closed the connection."));
        connector.Always = Bridge;
        var plugin = Plugin(host);
        await plugin.StartAsync(CancellationToken.None);

        await RunAsync(plugin, host, "pair", new() { ["SetupCode"] = "031-45-154" });
        await host.Changed.UntilAsync(() => host.Sink.CanonicalStateChanges.Count >= 2, "The first state of both devices");

        var log = string.Join('\n', host.LogLines);
        log.Should().Contain("retrying").And.NotContain("031-45-154").And.NotContain("03145154");
        log.Should().NotContain(Convert.ToBase64String(FakeConnector.Pairing.ControllerPrivateKey));
    }

    [Fact]
    public async Task A_pairing_removed_on_another_replica_ends_the_open_connection_and_removes_the_devices()
    {
        var host = Host();
        await ConnectedAsync(host);

        await Store(host).DeleteAsync(CancellationToken.None);
        await host.Changed.UntilAsync(() => host.Sink.Removed.Count == 2, "The removal of both devices");

        host.Sink.Removed.Should().BeEquivalentTo(LampId, MotionId);
    }

    [Fact]
    public async Task A_fenced_lease_closes_the_connection_at_once_and_without_marking_the_devices_offline()
    {
        var ownership = new FakeOwnership();
        var host = Host(ownership: ownership);
        var (plugin, session) = await ConnectedAsync(host, configured => configured.LeaseProbeInterval = TimeSpan.FromHours(1));

        ownership.Fence();
        await session.Disposed.CountAsync(1, "The closing of the connection");
        await ownership.Attempts.CountAsync(2, "The next lease attempt");

        host.Sink.AvailabilityChanges.Should().BeEmpty();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_device_the_bridge_cannot_reach_is_unavailable_until_it_answers_again()
    {
        pollInterval = TimeSpan.FromMilliseconds(5);
        var host = Host();
        var (_, session) = await ConnectedAsync(host);
        host.Sink.Reset();

        session.SetUnreachable(LampOn, true);
        await host.Changed.UntilAsync(() => host.Sink.AvailabilityChanges.Count > 0, "The lamp going unavailable");
        var reads = session.Reads.Count;
        await session.Reads.CountAsync(reads + 2, "Two more polls");
        var whileUnreachable = host.Sink.CanonicalStateChanges.Count;
        session.SetUnreachable(LampOn, false);
        await host.Changed.UntilAsync(() => host.States<LightDevice>().Any(), "The lamp coming back");

        whileUnreachable.Should().Be(0);
        host.Sink.AvailabilityChanges.Select(change => (change.DeviceSourceId, change.Online)).Should().Equal((LampId, false));
        host.States<LightDevice>().Single().Online.Should().BeTrue();
    }

    [Fact]
    public async Task A_read_older_than_three_intervals_makes_the_instance_degraded()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var host = Host();
        var (plugin, _) = await ConnectedAsync(host, configured => configured.Clock = clock);

        clock.Now += TimeSpan.FromHours(3);
        var before = plugin.GetHealth().Status;
        clock.Now += TimeSpan.FromSeconds(1);

        before.Should().Be(PluginHealthStatus.Healthy);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
    }

    [Fact]
    public async Task Health_names_why_the_connection_ended()
    {
        var host = Host();
        var (plugin, session) = await ConnectedAsync(host, configured => configured.Backoff = _ => TimeSpan.FromHours(1));

        session.Break(new HapProtocolException("An encrypted message from the accessory failed its authentication check."));
        await host.Changed.UntilAsync(() => host.Sink.AvailabilityChanges.Count == 2, "Both devices going unavailable");

        plugin.GetHealth().Should().Match<PluginHealthReport>(health =>
            health.Status == PluginHealthStatus.Degraded && health.Message!.Contains("failed its authentication check"));
    }

    [Fact]
    public async Task Stopping_closes_the_connection_and_releases_the_lease()
    {
        var ownership = new FakeOwnership();
        var host = Host(ownership: ownership);
        var (plugin, session) = await ConnectedAsync(host);

        await plugin.StopAsync(CancellationToken.None);

        session.Disposed.Count.Should().BePositive();
        ownership.Released.Count.Should().Be(1);
        host.Sink.AvailabilityChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task A_resync_publishes_every_device_again()
    {
        var host = Host();
        var (plugin, _) = await ConnectedAsync(host);
        host.Sink.Reset();

        await plugin.TriggerResyncAsync(CancellationToken.None);

        host.Sink.CanonicalStateChanges.Select(change => change.DeviceSourceId).Should().BeEquivalentTo(LampId, MotionId);
    }

    [Fact]
    public async Task A_command_before_the_connection_is_open_says_that_it_was_not_sent()
    {
        var plugin = Plugin(Host());
        await plugin.StartAsync(CancellationToken.None);

        var act = () => plugin.SendDeviceCommandAsync(LampId, DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true)), CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*was not sent*");
    }

    [Fact]
    public async Task The_factory_creates_a_plugin_that_starts_with_the_configuration_it_asks_for()
    {
        var factory = new HomeKitControllerPluginRegistration().GetPluginFactories().Single();
        var required = factory.ConfigurationSchema.Where(field => field.Required).ToDictionary(field => field.Name, _ => "192.0.2.40");

        await using var plugin = factory.Create(Instance, required, Host());

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Unknown);
        factory.RequestedPermissions.Should().Equal(PluginPermissions.Storage);
    }

    private static Task KeepUnconfirmedAsync(TestHost host) =>
        Store(host).SaveAsync(HapPairing.Unconfirmed(null, "controller-1", [4, 5, 6], [7, 8, 9]), CancellationToken.None);

    [Fact]
    public async Task A_pairing_whose_confirmation_was_lost_is_withdrawn_by_unpair_without_a_reset()
    {
        await using var accessory = new ScriptedAccessory { KeyAnswer = KeyAnswer.HangUp };
        var host = Host();
        var plugin = Plugin(host, accessory.Endpoint.Host);
        plugin.Connector = new HapConnector(TimeSpan.FromSeconds(30));
        plugin.EndpointResolver = new FakeResolver { Port = accessory.Endpoint.Port };

        var paired = await RunAsync(plugin, host, "pair", new() { ["SetupCode"] = ScriptedAccessory.SetupCode });
        var again = await RunAsync(plugin, host, "pair", new() { ["SetupCode"] = ScriptedAccessory.SetupCode });
        var kept = await Store(host).LoadAsync(CancellationToken.None);
        accessory.ReplyTlv(new Tlv8().Add(TlvType.State, 2));
        var withdrawn = await RunAsync(plugin, host, "unpair", []);

        paired.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("may hold the pairing").And.Contain("Unpair");
        again.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("not finished");
        kept!.IsConfirmed.Should().BeFalse();
        withdrawn.Should().BeOfType<ConfigFlowResult.Finish>();
        (await accessory.Requests.ReadAsync(TestContext.Current.CancellationToken)).Target.Should().Be("/pairings");
        (await Store(host).LoadAsync(CancellationToken.None)).Should().BeNull();
    }

    private async Task<(ConfigFlowResult Result, HapPairing? Left)> UnpairUnfinishedAsync(ScriptedAccessory answering, string? keptId)
    {
        var host = Host();
        await Store(host).SaveAsync(answering.Pairing with
        {
            AccessoryPairingId = keptId ?? string.Empty,
            AccessoryPublicKey = [],
            ControllerPrivateKey = HapCrypto.GenerateSigningKey().PrivateKey,
        }, CancellationToken.None);
        var plugin = Plugin(host, answering.Endpoint.Host);
        plugin.Connector = new HapConnector(TimeSpan.FromSeconds(30));
        plugin.EndpointResolver = new FakeResolver { Port = answering.Endpoint.Port };

        var result = await RunAsync(plugin, host, "unpair", []);
        return (result, await Store(host).LoadAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(true, ScriptedAccessory.PairingId)]
    [InlineData(false, null)]
    public async Task An_unfinished_pairing_keeps_its_key_when_what_answers_cannot_be_told_from_a_stranger(bool unpaired, string? keptId)
    {
        await using var answering = new ScriptedAccessory { RefusesUnpaired = unpaired };

        var (result, left) = await UnpairUnfinishedAsync(answering, keptId);

        result.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("another accessory").And.Contain("Forget").And.Contain("reset");
        left.Should().NotBeNull();
    }

    [Fact]
    public async Task An_unfinished_pairing_keeps_its_key_when_another_identifier_answers()
    {
        await using var answering = new ScriptedAccessory();

        var (result, left) = await UnpairUnfinishedAsync(answering, "11:22:33:44:55:66");

        result.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("Correct the accessory address").And.NotContain("Forget");
        left.Should().NotBeNull();
    }

    [Fact]
    public async Task An_unfinished_pairing_the_right_accessory_never_took_is_cleared()
    {
        await using var answering = new ScriptedAccessory();

        var (result, left) = await UnpairUnfinishedAsync(answering, "aa:bb:cc:dd:ee:ff");

        result.Should().BeOfType<ConfigFlowResult.Finish>();
        left.Should().BeNull();
    }

    [Fact]
    public async Task An_unconfirmed_pairing_opens_no_connection_and_health_says_what_to_do()
    {
        var ownership = new FakeOwnership();
        var host = Host(ownership: ownership);
        await KeepUnconfirmedAsync(host);
        var plugin = Plugin(host);

        await plugin.StartAsync(CancellationToken.None);
        await ownership.Probes.CountAsync(2, "Two lease probes while idle");

        connector.Connects.Count.Should().Be(0);
        plugin.GetHealth().Should().Match<PluginHealthReport>(health =>
            health.Status == PluginHealthStatus.NotConfigured && health.Message!.Contains("Unpair"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("""{"AccessoryPublicKey":"BAUG","ControllerPairingId":"c","ControllerPrivateKey":"BAUG","ControllerPublicKey":"BwgJ"}""")]
    public async Task Forget_clears_a_stored_pairing_that_cannot_be_read(string stored)
    {
        var host = Host();
        await PairedAsync(host);
        await host.Storage.PutBytesAsync(host.Objects.Keys.Single(), System.Text.Encoding.UTF8.GetBytes(stored), new PutOptions(Sensitive: true), CancellationToken.None);
        var plugin = Plugin(host);

        var refused = await RunAsync(plugin, host, "unpair", []);
        var forgotten = await RunAsync(plugin, host, "unpair", new() { ["Forget"] = "true" });

        refused.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("Forget");
        forgotten.Should().BeOfType<ConfigFlowResult.Finish>();
        host.Objects.Keys.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_accessory_at_the_address_is_named_and_never_answered_with_forget()
    {
        const string stranger = "Another accessory than the paired one answers at 192.0.2.40. Correct the accessory address.";
        var host = Host();
        await PairedAsync(host);
        connector.Always = () => throw new HapOtherAccessoryException(stranger);
        var plugin = Plugin(host);

        await plugin.StartAsync(CancellationToken.None);
        await connector.Connects.CountAsync(2, "A second connection attempt");
        var unpair = await RunAsync(plugin, host, "unpair", []);

        plugin.GetHealth().Message.Should().Contain("Correct the accessory address").And.NotContain("Forget");
        unpair.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("Correct the accessory address").And.NotContain("Forget");
        (await Store(host).LoadAsync(CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_refused_event_subscription_leaves_the_rest_working_and_is_asked_for_again_with_the_poll()
    {
        pollInterval = TimeSpan.FromMilliseconds(5);
        var host = Host();
        await PairedAsync(host);
        var session = Bridge();
        session.RefusedEvents.Add(Motion);
        connector.Sessions.Enqueue(() => session);
        var plugin = Plugin(host);

        await plugin.StartAsync(CancellationToken.None);
        await host.Changed.UntilAsync(() => host.Sink.CanonicalStateChanges.Count >= 2, "The first state of both devices");
        await session.Subscriptions.CountAsync(3, "The subscription asked for again");
        var health = plugin.GetHealth().Status;
        lock (session.Unreachable)
        {
            session.RefusedEvents.Clear();
        }

        await session.Subscriptions.UntilAsync(() => session.Subscribed.Contains(Motion), "The accepted subscription");

        health.Should().Be(PluginHealthStatus.Healthy);
        connector.Connects.Count.Should().Be(1);
        host.LogLines.Should().ContainSingle(line => line.Contains("refused to send events for characteristic 3.11"));
        session.Subscribed.Count(id => id == LampOn).Should().Be(1);
    }

    [Fact]
    public async Task A_partly_refused_command_publishes_what_the_accessory_really_took()
    {
        var host = Host();
        var (plugin, session) = await ConnectedAsync(host);
        session.WriteFailure = new HapCharacteristicException(-70410, "refused");
        session.AcceptedDespiteFailure[LampOn] = HapValue.Of(true);

        var act = () => plugin.SendDeviceCommandAsync(LampId, new DeviceCommand(DeviceType.Light,
            [DeviceCommandValue.Toggle("light.isOn", true), DeviceCommandValue.Number("light.brightness", 90)]), CancellationToken.None);

        await act.Should().ThrowAsync<HapCharacteristicException>();
        host.States<LightDevice>().Last().Should().Match<LightDevice>(light => light.IsOn && light.Brightness == 40);
    }

    [Fact]
    public async Task A_refusal_before_the_key_was_kept_leaves_the_pairing_another_replica_stored_meanwhile()
    {
        var host = Host();
        connector.Starting = () => PairedAsync(host);
        connector.StartFailure = new HapPairingException(HapPairingError.Unavailable, "already paired");

        await RunAsync(Plugin(host), host, "pair", new() { ["SetupCode"] = "031-45-154" });

        (await Store(host).LoadAsync(CancellationToken.None)).Should().BeEquivalentTo(FakeConnector.Pairing);
    }

    private HomeKitControllerPlugin PluginOf(TestHost host, IHapEndpointResolver resolver)
    {
        var plugin = Plugin(host);
        plugin.Connector = new HapConnector(TimeSpan.FromSeconds(30));
        plugin.EndpointResolver = resolver;
        return plugin;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unpair_that_does_not_find_the_accessory_at_the_address_asks_to_correct_it_and_warns_about_forget(bool confirmed)
    {
        var host = Host();
        await Store(host).SaveAsync(FakeConnector.Pairing with { AccessoryPublicKey = confirmed ? [1, 2, 3] : [] }, CancellationToken.None);
        var stranger = new HapAdvertisement(["192.0.2.40"], 40001, "11:11:11:11:11:11");
        var plugin = new HomeKitControllerPlugin(Instance, new Dictionary<string, string> { ["Host"] = "192.0.2.40" }, host)
        {
            Connector = connector,
            EndpointResolver = new MdnsHapEndpointResolver(new HeardOnTheNetwork(stranger)),
        };
        plugins.Add(plugin);

        var result = await RunAsync(plugin, host, "unpair", []);

        result.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should()
            .Contain(Hap.PairingId).And.Contain("Another device may have this address").And.Contain("orrect the accessory address")
            .And.Contain("may then need a factory reset");
        (await Store(host).LoadAsync(CancellationToken.None)).Should().NotBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Forget_says_only_that_the_accessory_may_still_hold_the_pairing(bool confirmed)
    {
        var host = Host();
        await Store(host).SaveAsync(FakeConnector.Pairing with { AccessoryPublicKey = confirmed ? [1, 2, 3] : [] }, CancellationToken.None);

        var result = await RunAsync(Plugin(host), host, "unpair", new() { ["Forget"] = "true" });

        result.Should().BeOfType<ConfigFlowResult.Finish>().Which.FinalConfig["Description"].Should().BeOfType<string>()
            .Which.Should().Contain("may still hold the pairing").And.Contain("factory reset");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_removal_whose_answer_is_lost_is_not_reported_as_nothing_changed(bool confirmed)
    {
        await using var accessory = new ScriptedAccessory();
        var host = Host();
        await Store(host).SaveAsync(confirmed ? accessory.Pairing : accessory.Pairing with { AccessoryPublicKey = [] }, CancellationToken.None);
        var plugin = PluginOf(host, new FakeResolver { Address = accessory.Endpoint.Host, Port = accessory.Endpoint.Port });

        var unpairing = RunAsync(plugin, host, "unpair", []);
        await accessory.Requests.ReadAsync(TestContext.Current.CancellationToken);
        accessory.HangUp();

        (await unpairing).Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should()
            .Contain("may have been removed").And.Contain("Forget").And.NotContain("Nothing was changed");
    }
}
