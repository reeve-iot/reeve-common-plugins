using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.Plugins.Shared.Mqtt;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class RetainedFlushTests
{
    private static string Switch(string id) => System.Text.Json.JsonSerializer.Serialize(new
    {
        unique_id = id, state_topic = $"relay/{id}/state", command_topic = $"relay/{id}/set",
        device = new { identifiers = new[] { "relay" }, name = "Relay" }
    });

    private static readonly string[] OnlyFirst = ["a"];

    private static readonly string[] Both = ["a", "b"];

    private static HashSet<string> Channels(TypedDiscoveredDevice device) =>
        ((DiscoveredSwitchDevice)device).Channels.Select(channel => channel.SourceId!).ToHashSet();

    private static string Sensor(string id) => System.Text.Json.JsonSerializer.Serialize(new
    {
        unique_id = id, state_topic = $"relay/{id}/state",
        device = new { identifiers = new[] { "relay" }, name = "Relay" }
    });

    private sealed record Rig(
        HaMqttDiscoveryPlugin Plugin, ManualTimeProvider Clock, DiscoveryRecorder Discovered, IMqttConnection Connection,
        IDeviceEventSink Sink, RecordingSettings Settings);

    private static Rig Build()
    {
        var clock = new ManualTimeProvider();
        var sink = Substitute.For<IDeviceEventSink>();
        var discovered = DiscoveryRecorder.AttachTo(sink);
        var connection = Substitute.For<IMqttConnection>();
        connection.IsConnected.Returns(true);
        var broker = Substitute.For<IMqttBroker>();
        broker.Open(Arg.Any<MqttConnectionOptions>()).Returns(connection);
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(sink);
        var settings = new RecordingSettings();
        host.TryGet<ISettingsStoreAccess>().Returns(settings);
        host.TryGet<IPluginConnectionOwnership>().Returns((IPluginConnectionOwnership?)null);
        host.TryGet<IMqttBroker>().Returns(broker);
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(),
            new Dictionary<string, string> { ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "2" }, host, clock);
        return new Rig(plugin, clock, discovered, connection, sink, settings);
    }

    private static Task<string?> SavedMapWhenPublishedAsync(Rig rig)
    {
        var saved = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sink.When(sink => sink.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()))
            .Do(_ => saved.TrySetResult(rig.Settings.Value));
        return saved.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static TaskCompletionSource HoldSubscription(Rig rig, string topic, TaskCompletionSource subscribing)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Connection.SubscribeAsync(Arg.Is<MqttSubscription>(s => s.TopicFilter == topic), Arg.Any<CancellationToken>())
            .Returns(_ => subscribing.TrySetResult() ? release.Task : Task.CompletedTask);
        return release;
    }

    [Fact]
    public Task A_device_whose_flush_takes_a_late_config_is_published_only_after_its_channel_numbers_are_saved() => Task.Run(async () =>
    {
        var rig = Build();
        var savedWhenPublished = SavedMapWhenPublishedAsync(rig);
        var subscribing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = HoldSubscription(rig, "relay/a/state", subscribing);
        await rig.Plugin.StartAsync(default);

        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/a/config", Switch("a"), retained: true, default);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await subscribing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await rig.Plugin.ProcessMessageAsync("homeassistant/sensor/temperature/config", Sensor("temperature"), retained: true, default);
        release.SetResult();

        HaChannelNumberMap.Deserialize(await savedWhenPublished).ForDevice("relay").Should().ContainKey("a");
        await rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task A_device_whose_flush_was_interrupted_after_numbering_it_is_published_only_after_its_channel_numbers_are_saved() => Task.Run(async () =>
    {
        var rig = Build();
        var savedWhenPublished = SavedMapWhenPublishedAsync(rig);
        var subscribing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = HoldSubscription(rig, "relay/a/state", subscribing);
        await rig.Plugin.StartAsync(default);

        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/a/config", Switch("a"), retained: true, default);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await subscribing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Clock.NextDueAt.Should().BeNull();
        var retrying = rig.Clock.WhenAnyTimerArmedAsync();
        release.SetCanceled();
        await retrying;
        rig.Clock.Advance(TimeSpan.FromSeconds(1));

        HaChannelNumberMap.Deserialize(await savedWhenPublished).ForDevice("relay").Should().ContainKey("a");
        await rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task A_device_whose_flush_was_cut_short_by_a_restart_is_published_only_after_its_channel_numbers_are_saved() => Task.Run(async () =>
    {
        var rig = Build();
        var savedWhenPublished = SavedMapWhenPublishedAsync(rig);
        var subscribing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Connection.SubscribeAsync(Arg.Is<MqttSubscription>(s => s.TopicFilter == "relay/a/state"), Arg.Any<CancellationToken>())
            .Returns(call => subscribing.TrySetResult() ? Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>()) : Task.CompletedTask);
        await rig.Plugin.StartAsync(default);
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/a/config", Switch("a"), retained: true, default);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await subscribing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await rig.Plugin.StopAsync(default);
        savedWhenPublished.IsCompleted.Should().BeFalse();

        await rig.Plugin.StartAsync(default);
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/a/config", Switch("a"), retained: true, default);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));

        HaChannelNumberMap.Deserialize(await savedWhenPublished).ForDevice("relay").Should().ContainKey("a");
        await rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task A_live_device_whose_save_was_cancelled_is_published_only_after_its_channel_numbers_are_saved() => Task.Run(async () =>
    {
        var rig = Build();
        var savedWhenPublished = SavedMapWhenPublishedAsync(rig);
        await rig.Plugin.StartAsync(default);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Settings.Gate = reading.Task;
        using var cancel = new CancellationTokenSource();
        var first = rig.Plugin.ProcessMessageAsync("homeassistant/switch/a/config", Switch("a"), retained: false, cancel.Token);
        rig.Settings.GateTaken.Should().BeTrue();
        await cancel.CancelAsync();
        await first.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
        rig.Settings.Gate = null;

        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/a/config", Switch("a"), retained: false, default);

        HaChannelNumberMap.Deserialize(await savedWhenPublished).ForDevice("relay").Should().ContainKey("a");
        await rig.Plugin.StopAsync(default);
    });

    private static List<(HashSet<string> Channels, HashSet<string> Saved)> RecordPublications(Rig rig)
    {
        var publications = new List<(HashSet<string> Channels, HashSet<string> Saved)>();
        rig.Sink.When(sink => sink.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()))
            .Do(call =>
            {
                var saved = HaChannelNumberMap.Deserialize(rig.Settings.Value).ForDevice("relay").Keys.ToHashSet();
                lock (publications) publications.Add((Channels((TypedDiscoveredDevice)call[0]), saved));
            });
        return publications;
    }

    [Fact]
    public Task A_removal_while_its_device_waits_for_a_channel_number_save_is_published_only_after_the_save() => Task.Run(async () =>
    {
        var rig = Build();
        var publications = RecordPublications(rig);
        await rig.Plugin.StartAsync(default);
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/a/config", Switch("a"), retained: false, default);
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/c/config", Switch("c"), retained: false, default);
        rig.Settings.FailSaves = true;
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/b/config", Switch("b"), retained: false, default);
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/c/config", "{}", retained: false, default);
        rig.Settings.FailSaves = false;
        await rig.Clock.WhenAnyTimerArmedAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(1));

        await rig.Discovered.WhenCountAsync(3);
        lock (publications)
        {
            publications.Should().OnlyContain(publication => publication.Channels.IsSubsetOf(publication.Saved));
            publications[^1].Channels.Should().BeEquivalentTo(Both);
        }
        await rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task A_device_whose_held_channel_was_removed_stops_degrading_health_once_a_later_save_succeeds() => Task.Run(async () =>
    {
        var rig = Build();
        await rig.Plugin.StartAsync(default);
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/a/config", Switch("a"), retained: false, default);
        rig.Settings.FailSaves = true;
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/b/config", Switch("b"), retained: false, default);
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/b/config", "{}", retained: false, default);
        rig.Settings.FailSaves = false;

        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/c/config", Switch("c"), retained: false, default);

        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        await rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task A_config_that_arrives_while_its_device_is_being_flushed_is_published_with_that_flush() => Task.Run(async () =>
    {
        var rig = Build();
        var subscribing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Connection.SubscribeAsync(Arg.Is<MqttSubscription>(s => s.TopicFilter == "relay/a/state"), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                subscribing.TrySetResult();
                return release.Task;
            });
        await rig.Plugin.StartAsync(default);

        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/a/config", Switch("a"), retained: true, default);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await subscribing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/b/config", Switch("b"), retained: true, default);
        rig.Clock.NextDueAt.Should().BeNull("a config buffered during its device's flush waits for that flush, not for a new quiet period");
        release.SetResult();
        await WhenEarlierFlushesEndedAsync(rig);

        rig.Discovered.Devices.Where(device => device.SourceId == "relay").Should().ContainSingle()
            .Which.Should().Match<TypedDiscoveredDevice>(device => Channels(device).SetEquals(Both));
        (await rig.Plugin.RedescribeDeviceAsync("relay", new RedescribeOptions(), default))
            .Should().BeOfType<RedescribeResult.Described>("nothing of the device stays buffered after its flush");
        await rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task A_component_removed_while_its_device_is_being_flushed_is_left_out_of_that_flush() => Task.Run(async () =>
    {
        var rig = Build();
        var release = await FlushUntilNumbersAreSavedAsync(rig, "a", "b");

        var removal = rig.Plugin.ProcessMessageAsync("homeassistant/switch/b/config", string.Empty, retained: false, default);
        release.SetResult();
        await removal;
        await WhenEarlierFlushesEndedAsync(rig);

        rig.Discovered.Devices.Where(device => device.SourceId == "relay").Should().NotBeEmpty()
            .And.OnlyContain(device => Channels(device).SetEquals(OnlyFirst));
        await rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task A_component_removed_and_announced_again_unchanged_during_a_flush_is_published() => Task.Run(async () =>
    {
        var rig = Build();
        var subscribing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = HoldSubscription(rig, "relay/b/state", subscribing);
        await rig.Plugin.StartAsync(default);
        foreach (var id in Both)
            await rig.Plugin.ProcessMessageAsync($"homeassistant/switch/{id}/config", Switch(id), retained: true, default);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await subscribing.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/a/config", string.Empty, retained: false, default);
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/a/config", Switch("a"), retained: false, default);
        release.SetResult();
        await WhenEarlierFlushesEndedAsync(rig);

        Channels(rig.Discovered.Devices.Last(device => device.SourceId == "relay")).Should().BeEquivalentTo(Both);
        await rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task A_device_removed_while_it_is_being_flushed_is_not_published_again() => Task.Run(async () =>
    {
        var rig = Build();
        var release = await FlushUntilNumbersAreSavedAsync(rig, "a");

        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/a/config", string.Empty, retained: false, default);
        await rig.Sink.Received(1).DeviceRemovedAsync("relay", Arg.Any<CancellationToken>());
        release.SetResult();
        await WhenEarlierFlushesEndedAsync(rig);

        rig.Discovered.Devices.Should().NotContain(device => device.SourceId == "relay");
        await rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task A_removal_that_ends_after_a_flush_added_a_component_keeps_that_component() => Task.Run(async () =>
    {
        var rig = Build();
        await rig.Plugin.StartAsync(default);
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/a/config", Switch("a"), retained: false, default);
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/c/config", Switch("c"), retained: false, default);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Connection.UnsubscribeAsync("relay/c/state", Arg.Any<CancellationToken>()).Returns(release.Task);
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/b/config", Switch("b"), retained: true, default);

        var removal = rig.Plugin.ProcessMessageAsync("homeassistant/switch/c/config", string.Empty, retained: false, default);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await rig.Discovered.WhenCountAsync(3);
        release.SetResult();
        await removal;

        Channels(rig.Discovered.Devices[^1]).Should().BeEquivalentTo(Both);
        await rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task A_device_registered_again_by_a_flush_outlives_the_removal_of_its_former_last_component() => Task.Run(async () =>
    {
        var rig = Build();
        var events = new List<string>();
        rig.Sink.When(sink => sink.DeviceRemovedAsync("relay", Arg.Any<CancellationToken>())).Do(_ => events.Add("removed"));
        rig.Sink.When(sink => sink.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()))
            .Do(call => events.Add(string.Join(',', Channels((TypedDiscoveredDevice)call[0]))));
        await rig.Plugin.StartAsync(default);
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/a/config", Switch("a"), retained: false, default);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Connection.UnsubscribeAsync("relay/a/state", Arg.Any<CancellationToken>()).Returns(release.Task);
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/b/config", Switch("b"), retained: true, default);

        var removal = rig.Plugin.ProcessMessageAsync("homeassistant/switch/a/config", string.Empty, retained: false, default);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await rig.Discovered.WhenCountAsync(2);
        release.SetResult();
        await removal;

        events[^1].Should().Be("b");
        await rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task A_device_removed_while_the_host_takes_its_flush_ends_as_removed() => Task.Run(async () =>
    {
        var rig = Build();
        var events = new List<string>();
        var removal = Task.CompletedTask;
        rig.Sink.When(sink => sink.DeviceRemovedAsync("relay", Arg.Any<CancellationToken>())).Do(_ => events.Add("removed"));
        rig.Sink.DeviceDiscoveredAsync(Arg.Is<TypedDiscoveredDevice>(device => device.SourceId == "relay"), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                removal = rig.Plugin.ProcessMessageAsync("homeassistant/switch/a/config", string.Empty, retained: false, default);
                await Task.Yield();
                events.Add("published");
            });
        await rig.Plugin.StartAsync(default);
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/a/config", Switch("a"), retained: true, default);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await WhenEarlierFlushesEndedAsync(rig);
        await removal;

        events.Should().Equal("published", "removed");
        await rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task A_component_removed_while_the_host_takes_its_flush_is_left_out_in_the_end() => Task.Run(async () =>
    {
        var rig = Build();
        var taken = new List<HashSet<string>>();
        var removal = Task.CompletedTask;
        rig.Sink.DeviceDiscoveredAsync(Arg.Is<TypedDiscoveredDevice>(device => device.SourceId == "relay"), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var channels = Channels((TypedDiscoveredDevice)call[0]);
                if (channels.Contains("b"))
                    removal = rig.Plugin.ProcessMessageAsync("homeassistant/switch/b/config", string.Empty, retained: false, default);
                await Task.Yield();
                taken.Add(channels);
            });
        await rig.Plugin.StartAsync(default);
        foreach (var id in Both)
            await rig.Plugin.ProcessMessageAsync($"homeassistant/switch/{id}/config", Switch(id), retained: true, default);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await WhenEarlierFlushesEndedAsync(rig);
        await removal;

        taken[^1].Should().BeEquivalentTo(OnlyFirst);
        await rig.Plugin.StopAsync(default);
    });

    private static string SwitchOf(string device, string id) => System.Text.Json.JsonSerializer.Serialize(new
    {
        unique_id = id, state_topic = $"{device}/{id}/state", command_topic = $"{device}/{id}/set",
        device = new { identifiers = new[] { device }, name = device }
    });

    private sealed record HeldHandOver(Rig Rig, Dictionary<string, HashSet<string>> InReeve, TaskCompletionSource Release)
    {
        public Task ConfigAsync(string device, string id, bool present, bool retained = false) =>
            Rig.Plugin.ProcessMessageAsync($"homeassistant/switch/{device}/{id}/config", present ? SwitchOf(device, id) : string.Empty, retained, default)
                .WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task<HeldHandOver> HoldTheHandOverOfAsync(string heldDevice, params string[] liveDevices)
    {
        var rig = Build();
        var inReeve = new Dictionary<string, HashSet<string>>();
        var taking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sink.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var device = (TypedDiscoveredDevice)call[0];
            if (device.SourceId == heldDevice && taking.TrySetResult()) await release.Task;
            lock (inReeve) inReeve[device.SourceId] = Channels(device);
        });
        rig.Sink.When(sink => sink.DeviceRemovedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => { lock (inReeve) inReeve.Remove((string)call[0]); });
        var held = new HeldHandOver(rig, inReeve, release);
        await rig.Plugin.StartAsync(default);
        foreach (var device in liveDevices) await held.ConfigAsync(device, "a", present: true);
        await held.ConfigAsync(heldDevice, "a", present: true, retained: true);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await taking.Task.WaitAsync(TimeSpan.FromSeconds(5));
        return held;
    }

    [Fact]
    public Task Messages_of_other_devices_do_not_wait_for_a_device_the_host_is_taking() => Task.Run(async () =>
    {
        var held = await HoldTheHandOverOfAsync("slow", "lamp", "gone");

        await held.ConfigAsync("new", "a", present: true);
        await held.ConfigAsync("gone", "a", present: false);
        await held.Rig.Plugin.ProcessMessageAsync("lamp/a/state", "ON", retained: false, default).WaitAsync(TimeSpan.FromSeconds(5));

        lock (held.InReeve) held.InReeve.Keys.Should().BeEquivalentTo("lamp", "new");
        await held.Rig.Sink.Received(1).DeviceStateChangedAsync("lamp", Arg.Any<Reeve.Contracts.Devices.Canonical.CanonicalDevice>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        held.Release.SetResult();
        await held.Rig.Plugin.StopAsync(default);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Changes_of_the_device_the_host_is_taking_do_not_wait_and_reach_it_afterwards(bool announcedAgain) => Task.Run(async () =>
    {
        var held = await HoldTheHandOverOfAsync("slow", "lamp");

        await held.ConfigAsync("slow", "b", present: true);
        await held.ConfigAsync("slow", "a", present: false);
        await held.ConfigAsync("slow", "b", present: false);
        if (announcedAgain) await held.ConfigAsync("slow", "b", present: true);
        await held.Rig.Plugin.ProcessMessageAsync("lamp/a/state", "ON", retained: false, default).WaitAsync(TimeSpan.FromSeconds(5));
        held.Release.SetResult();
        await WhenEarlierFlushesEndedAsync(held.Rig);

        lock (held.InReeve)
        {
            held.InReeve.ContainsKey("slow").Should().Be(announcedAgain);
            if (announcedAgain) held.InReeve["slow"].Should().BeEquivalentTo("b");
        }
        await held.Rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task A_removal_left_to_the_flush_that_is_handing_the_device_over_is_retried_when_the_host_fails_to_take_it() => Task.Run(async () =>
    {
        var held = await HoldTheHandOverOfAsync("slow");
        var attempts = 0;
        var removed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        held.Rig.Sink.DeviceRemovedAsync("slow", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref attempts) == 1) throw new InvalidOperationException("the host is busy");
            removed.TrySetResult();
            return Task.CompletedTask;
        });

        await held.ConfigAsync("slow", "a", present: false);
        held.Release.SetResult();
        await held.Rig.Clock.WhenAnyTimerArmedAsync();
        held.Rig.Clock.Advance(TimeSpan.FromSeconds(1));

        await removed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await held.Rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task A_device_that_changes_whenever_the_host_takes_it_lets_the_others_through_and_ends_as_it_is() => Task.Run(async () =>
    {
        const int Enough = 40;
        var rig = Build();
        var restless = new HashSet<string>();
        var changes = 0;
        var failing = true;
        var quietPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restlessIsCurrent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task AnnounceAsync(string device, string id) =>
            rig.Plugin.ProcessMessageAsync($"homeassistant/switch/{device}/{id}/config", SwitchOf(device, id), retained: false, default);
        rig.Sink.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            if (failing) throw new InvalidOperationException("the host is busy");
            var device = (TypedDiscoveredDevice)call[0];
            if (device.SourceId == "quiet")
            {
                quietPublished.TrySetResult();
                return;
            }
            if (!quietPublished.Task.IsCompleted && changes < Enough)
            {
                var next = $"n{changes++}";
                restless.Add(next);
                await AnnounceAsync("restless", next);
            }
            else if (Channels(device).SetEquals(restless)) restlessIsCurrent.TrySetResult();
        });
        await rig.Plugin.StartAsync(default);
        restless.Add("a");
        await AnnounceAsync("restless", "a");
        await AnnounceAsync("quiet", "a");
        failing = false;
        await rig.Clock.WhenAnyTimerArmedAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(1));

        await quietPublished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        changes.Should().BeLessThan(Enough, "the quiet device must not wait until the other one stops changing");
        await rig.Clock.WhenAnyTimerArmedAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        await restlessIsCurrent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task No_further_hand_over_begins_once_the_tenure_has_ended() => Task.Run(async () =>
    {
        var rig = Build();
        var calls = 0;
        var taking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sink.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            if (Interlocked.Increment(ref calls) > 1) return;
            using var onEnd = ((CancellationToken)call[1]).Register(() => ended.TrySetResult());
            taking.TrySetResult();
            await release.Task;
        });
        await rig.Plugin.StartAsync(default);
        foreach (var id in Both)
            await rig.Plugin.ProcessMessageAsync($"homeassistant/switch/{id}/config", Switch(id), retained: true, default);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await taking.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/b/config", string.Empty, retained: false, default);

        var stop = rig.Plugin.StopAsync(default);
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));
        release.SetResult();
        await stop;

        calls.Should().Be(1);
    });

    private static Task RelayConfigAsync(Rig rig, string id, bool present, bool retained) => rig.Plugin.ProcessMessageAsync(
        $"homeassistant/switch/{id}/config", present ? Switch(id) : string.Empty, retained, default);

    [Fact]
    public Task A_device_whose_last_config_is_removed_while_it_settles_is_reported_as_removed_once_settled() => Task.Run(async () =>
    {
        var rig = Build();
        await rig.Plugin.StartAsync(default);
        foreach (var id in Both) await RelayConfigAsync(rig, id, present: true, retained: true);

        foreach (var id in Both) await RelayConfigAsync(rig, id, present: false, retained: false);

        await rig.Sink.DidNotReceiveWithAnyArgs().DeviceRemovedAsync(default!, default);
        await WhenEarlierFlushesEndedAsync(rig);
        await rig.Sink.Received(1).DeviceRemovedAsync("relay", Arg.Any<CancellationToken>());
        rig.Discovered.Devices.Should().OnlyContain(device => device.SourceId == "probe");
        await rig.Plugin.StopAsync(default);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_device_that_keeps_or_gets_a_config_while_it_settles_is_not_reported_as_removed(bool arrivesAfterTheRemoval) => Task.Run(async () =>
    {
        var rig = Build();
        await rig.Plugin.StartAsync(default);
        await RelayConfigAsync(rig, "a", present: true, retained: true);
        if (!arrivesAfterTheRemoval) await RelayConfigAsync(rig, "b", present: true, retained: true);
        await RelayConfigAsync(rig, "a", present: false, retained: false);
        if (arrivesAfterTheRemoval) await RelayConfigAsync(rig, "b", present: true, retained: true);

        await WhenEarlierFlushesEndedAsync(rig);

        await rig.Sink.DidNotReceiveWithAnyArgs().DeviceRemovedAsync(default!, default);
        Channels(rig.Discovered.Devices.Single(device => device.SourceId == "relay")).Should().BeEquivalentTo("b");
        await rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task A_device_whose_last_config_is_removed_while_the_flush_takes_another_device_is_reported_as_removed() => Task.Run(async () =>
    {
        var rig = Build();
        var taking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sink.DeviceDiscoveredAsync(Arg.Is<TypedDiscoveredDevice>(device => device.SourceId == "slow"), Arg.Any<CancellationToken>())
            .Returns(_ => taking.TrySetResult() ? release.Task : Task.CompletedTask);
        await rig.Plugin.StartAsync(default);
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/slow/a/config", SwitchOf("slow", "a"), retained: true, default);
        await RelayConfigAsync(rig, "a", present: true, retained: true);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await taking.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await RelayConfigAsync(rig, "a", present: false, retained: false);
        release.SetResult();
        await WhenEarlierFlushesEndedAsync(rig);

        await rig.Sink.Received(1).DeviceRemovedAsync("relay", Arg.Any<CancellationToken>());
        await rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task A_removal_waiting_for_its_retry_survives_a_flush_whose_configs_of_that_device_are_gone() => Task.Run(async () =>
    {
        var rig = Build();
        var attempts = 0;
        var removed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sink.DeviceRemovedAsync("gone", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref attempts) == 1) throw new InvalidOperationException("the host is busy");
            removed.TrySetResult();
            return Task.CompletedTask;
        });
        var taking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sink.DeviceDiscoveredAsync(Arg.Is<TypedDiscoveredDevice>(device => device.SourceId == "slow"), Arg.Any<CancellationToken>())
            .Returns(_ => taking.TrySetResult() ? release.Task : Task.CompletedTask);
        Task ConfigAsync(string device, string id, bool present, bool retained) => rig.Plugin.ProcessMessageAsync(
            $"homeassistant/switch/{device}/{id}/config", present ? SwitchOf(device, id) : string.Empty, retained, default);
        await rig.Plugin.StartAsync(default);
        await ConfigAsync("gone", "a", present: true, retained: false);
        await ConfigAsync("gone", "a", present: false, retained: false);
        await ConfigAsync("slow", "a", present: true, retained: true);
        await ConfigAsync("gone", "b", present: true, retained: true);
        await rig.Clock.WhenAnyTimerArmedAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await taking.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await ConfigAsync("gone", "b", present: false, retained: false);
        release.SetResult();

        await removed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await rig.Plugin.StopAsync(default);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_removal_the_host_fails_to_take_is_reported_again(bool wholeDevice) => Task.Run(async () =>
    {
        var rig = Build();
        await rig.Plugin.StartAsync(default);
        foreach (var id in wholeDevice ? OnlyFirst : Both)
            await rig.Plugin.ProcessMessageAsync($"homeassistant/switch/{id}/config", Switch(id), retained: false, default);
        var failed = false;
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task FailOnce()
        {
            if (failed) reported.TrySetResult();
            else
            {
                failed = true;
                throw new InvalidOperationException("the host is busy");
            }
            return Task.CompletedTask;
        }
        rig.Sink.DeviceRemovedAsync("relay", Arg.Any<CancellationToken>()).Returns(_ => FailOnce());
        rig.Sink.DeviceDiscoveredAsync(Arg.Is<TypedDiscoveredDevice>(device => Channels(device).SetEquals(OnlyFirst)), Arg.Any<CancellationToken>())
            .Returns(_ => FailOnce());

        await rig.Plugin.ProcessMessageAsync($"homeassistant/switch/{(wholeDevice ? "a" : "b")}/config", string.Empty, retained: false, default);
        await rig.Clock.WhenAnyTimerArmedAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(1));

        await reported.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task A_device_whose_configs_keep_arriving_lets_the_other_settled_devices_publish() => Task.Run(async () =>
    {
        var rig = Build();
        var otherPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sink.When(sink => sink.DeviceDiscoveredAsync(Arg.Is<TypedDiscoveredDevice>(device => device.SourceId == "probe"), Arg.Any<CancellationToken>()))
            .Do(_ => otherPublished.TrySetResult());
        var announced = 0;
        rig.Connection.SubscribeAsync(Arg.Is<MqttSubscription>(s => s.TopicFilter.StartsWith("relay/")), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await Task.Yield();
                if (otherPublished.Task.IsCompleted || announced == 40) return;
                var next = $"n{announced++}";
                await rig.Plugin.ProcessMessageAsync($"homeassistant/switch/{next}/config", Switch(next), retained: true, default);
            });
        await rig.Plugin.StartAsync(default);
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/a/config", Switch("a"), retained: true, default);
        await rig.Plugin.ProcessMessageAsync("homeassistant/sensor/probe/config", Probe, retained: true, default);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));

        await otherPublished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        announced.Should().BeLessThan(40, "the other device must not wait until the configs stop arriving");
        await rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task Stops_that_overlap_the_disposal_end_without_an_error() => Task.Run(async () =>
    {
        var rig = Build();
        await rig.Plugin.StartAsync(default);
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Connection.DisposeAsync().Returns(_ => new ValueTask(closing.Task));

        var first = rig.Plugin.StopAsync(default);
        var disposal = rig.Plugin.DisposeAsync().AsTask();
        var second = rig.Plugin.StopAsync(default);
        closing.SetResult();

        await Task.WhenAll(first, disposal, second).WaitAsync(TimeSpan.FromSeconds(5));
        await rig.Plugin.Invoking(plugin => plugin.StartAsync(default)).Should().ThrowAsync<ObjectDisposedException>();
    });

    private const string Probe = """{"unique_id":"probe","state_topic":"probe/state","device":{"identifiers":["probe"],"name":"Probe"}}""";

    private static async Task<TaskCompletionSource> FlushUntilNumbersAreSavedAsync(Rig rig, params string[] switches)
    {
        await rig.Plugin.StartAsync(default);
        foreach (var id in switches)
            await rig.Plugin.ProcessMessageAsync($"homeassistant/switch/{id}/config", Switch(id), retained: true, default);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Settings.Gate = release.Task;
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await rig.Settings.WhenGateTaken.WaitAsync(TimeSpan.FromSeconds(5));
        return release;
    }

    private static async Task WhenEarlierFlushesEndedAsync(Rig rig)
    {
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sink.When(sink => sink.DeviceDiscoveredAsync(Arg.Is<TypedDiscoveredDevice>(device => device.SourceId == "probe"), Arg.Any<CancellationToken>()))
            .Do(_ => published.TrySetResult());
        await rig.Plugin.ProcessMessageAsync("homeassistant/sensor/probe/config", Probe, retained: true, default);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public Task A_config_that_arrives_while_its_device_is_published_is_flushed_again_in_the_same_pass() => Task.Run(async () =>
    {
        var clock = new ManualTimeProvider();
        var sink = Substitute.For<IDeviceEventSink>();
        var published = new List<TypedDiscoveredDevice>();
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sink.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            int count;
            lock (published)
            {
                published.Add((TypedDiscoveredDevice)call[0]);
                count = published.Count;
            }
            if (count > 1) return Task.CompletedTask;
            publishing.TrySetResult();
            return release.Task;
        });
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(),
            new Dictionary<string, string> { ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "2" },
            LoneReplica.Host(sink, new RecordingSettings()), clock);

        int PublishedCount()
        {
            lock (published) return published.Count;
        }

        await plugin.ProcessMessageAsync("homeassistant/switch/a/config", Switch("a"), retained: true, default);
        clock.Advance(TimeSpan.FromSeconds(2));
        await publishing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await plugin.ProcessMessageAsync("homeassistant/switch/b/config", Switch("b"), retained: true, default);
        release.SetResult();

        await LoneReplica.WaitAsync(() => plugin.RetainedConfigCount == 0 && PublishedCount() == 2);
        lock (published)
        {
            Channels(published[0]).Should().BeEquivalentTo(OnlyFirst);
            Channels(published[1]).Should().BeEquivalentTo(Both);
        }
        clock.NextDueAt.Should().BeNull();
    });
}
