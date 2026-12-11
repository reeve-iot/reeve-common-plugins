using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Shared.Mqtt;
using Reeve.Plugins.HaMqttDiscovery;
using Xunit;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public class ChannelNumberStabilityTests
{
    private static HaComponentConfig Switch(string id) => new()
    {
        ComponentType = "switch", NodeId = "", ObjectId = id, UniqueId = id,
        StateTopic = $"device/{id}/state", CommandTopic = $"device/{id}/set",
        DeviceSourceId = "stable-device"
    };

    private static Dictionary<string, int> Numbers(TypedDiscoveredDevice device) =>
        ((DiscoveredSwitchDevice)device).Channels.ToDictionary(c => c.SourceId!, c => c.Index);

    [Fact]
    public void ChannelAddedMidList_ExistingChannelNumbersUnchanged()
    {
        var numbers = new HaChannelNumberMap();
        var registry = new HaDeviceRegistry(numbers);
        registry.AddOrUpdate(Switch("a")); registry.AddOrUpdate(Switch("c"));
        var before = Numbers(registry.AddOrUpdate(Switch("b"))!.DiscoveredDevice);
        before["a"].Should().Be(1);
        before["c"].Should().Be(2);
        before["b"].Should().Be(3);
    }

    [Fact]
    public void ChannelRemoved_OthersUnchanged()
    {
        var numbers = new HaChannelNumberMap();
        var registry = new HaDeviceRegistry(numbers);
        registry.AddOrUpdate(Switch("a")); registry.AddOrUpdate(Switch("b")); registry.AddOrUpdate(Switch("c"));
        registry.RemoveComponent("switch", "", "b");
        Numbers(registry.AddOrUpdate(Switch("d"))!.DiscoveredDevice).Should().Contain(new Dictionary<string, int> { ["a"] = 1, ["c"] = 3, ["d"] = 4 });
    }

    [Fact]
    public void ChannelRemovedThenReAdded_SameNumber()
    {
        var numbers = new HaChannelNumberMap();
        var registry = new HaDeviceRegistry(numbers);
        registry.AddOrUpdate(Switch("a")); registry.AddOrUpdate(Switch("b"));
        var before = numbers.GetOrAssign("stable-device", "b");
        registry.RemoveComponent("switch", "", "b");
        registry.AddOrUpdate(Switch("b"));
        numbers.GetOrAssign("stable-device", "b").Should().Be(before);
    }

    [Fact]
    public void ChangedObjectIdWithSameUniqueId_KeepsNumber()
    {
        var map = new HaChannelNumberMap();
        var registry = new HaDeviceRegistry(map);
        var first = new HaComponentConfig { ComponentType = "switch", ObjectId = "old", UniqueId = "stable", StateTopic = "old/state", CommandTopic = "old/set", DeviceSourceId = "stable-device" };
        var renamed = new HaComponentConfig { ComponentType = "switch", ObjectId = "new", UniqueId = "stable", StateTopic = "new/state", CommandTopic = "new/set", DeviceSourceId = "stable-device" };
        registry.AddOrUpdate(first);
        registry.AddOrUpdate(renamed);
        map.TryGet("stable-device", "stable", out var number).Should().BeTrue();
        number.Should().Be(1);
        map.ForDevice("stable-device").Should().ContainSingle().Which.Key.Should().Be("stable");
    }

    [Fact]
    public void InitialBurstUsesObjectIdOrderRatherThanUniqueIdOrder()
    {
        var numbers = new HaChannelNumberMap();
        numbers.AssignInitialSorted("device", new[] { ("z-object", "a-unique"), ("a-object", "z-unique") });
        numbers.ForDevice("device").Should().Contain(new Dictionary<string, int> { ["z-unique"] = 1, ["a-unique"] = 2 });
    }

    [Fact]
    public void NewChannelAfterRemoval_DoesNotTakeRemovedNumber()
    {
        var numbers = new HaChannelNumberMap();
        var registry = new HaDeviceRegistry(numbers);
        registry.AddOrUpdate(Switch("a")); registry.AddOrUpdate(Switch("b"));
        registry.RemoveComponent("switch", "", "b");
        registry.AddOrUpdate(Switch("c"));
        numbers.GetOrAssign("stable-device", "c").Should().Be(3);
    }

    [Fact]
    public void AfterRestart_NumbersUnchanged()
    {
        var first = new HaChannelNumberMap();
        first.GetOrAssign("d", "alpha").Should().Be(1);
        first.GetOrAssign("d", "beta").Should().Be(2);
        var restarted = HaChannelNumberMap.Deserialize(first.Serialize());
        restarted.GetOrAssign("d", "alpha").Should().Be(1);
        restarted.GetOrAssign("d", "beta").Should().Be(2);
    }

    [Fact]
    public void NoMapDiscovery_AssignsChannelsAsConfigsArrive()
    {
        var registry = new HaDeviceRegistry();
        registry.AddOrUpdate(Switch("a"));
        registry.AddOrUpdate(Switch("b"));
        var device = registry.AddOrUpdate(Switch("c"))!.DiscoveredDevice;
        Numbers(device).Should().Contain(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2, ["c"] = 3 });
    }

    [Fact]
    public void ReplicaMerge_StoredAssignmentsWinAndLocalEntriesAreKept()
    {
        var firstReplica = new HaChannelNumberMap();
        firstReplica.GetOrAssign("device", "stable-id").Should().Be(1);
        firstReplica.GetOrAssign("device", "replica-local").Should().Be(2);
        var secondReplica = new HaChannelNumberMap();
        secondReplica.GetOrAssign("device", "stable-id").Should().Be(1);
        secondReplica.GetOrAssign("device", "other-local").Should().Be(2);

        secondReplica.MergeFrom(firstReplica);
        firstReplica.MergeFrom(secondReplica);
        firstReplica.ForDevice("device")["stable-id"].Should().Be(1);
        secondReplica.ForDevice("device")["stable-id"].Should().Be(1);
        firstReplica.ForDevice("device").Keys.Should().Contain("replica-local").And.Contain("other-local");
        secondReplica.ForDevice("device").Keys.Should().Contain("replica-local").And.Contain("other-local");
        firstReplica.ForDevice("device").Values.Should().OnlyHaveUniqueItems();
        secondReplica.ForDevice("device").Values.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void AddInMiddleAndRestart_StateAndCommandsKeepEachObjectsNumber()
    {
        var map = new HaChannelNumberMap();
        var first = new HaDeviceRegistry(map);
        first.AddOrUpdate(Switch("a"));
        first.AddOrUpdate(Switch("c"));
        first.AddOrUpdate(Switch("b"));
        var restarted = new HaDeviceRegistry(HaChannelNumberMap.Deserialize(map.Serialize()));
        restarted.AddOrUpdate(Switch("a"));
        restarted.AddOrUpdate(Switch("c"));
        restarted.AddOrUpdate(Switch("b"));

        foreach (var (id, number) in new[] { ("a", 1), ("c", 2), ("b", 3) })
        {
            restarted.TryGetStateEntries($"device/{id}/state", out var state).Should().BeTrue();
            state.Should().ContainSingle().Which.StateKey.Should().Be(number == 1 ? "state" : $"state_l{number}");
            restarted.TryGetCommandRoutes("stable-device", out var routes).Should().BeTrue();
            var commandKey = number == 1 ? "state" : $"state_l{number}";
            routes!.Should().ContainKey(commandKey);
            routes[commandKey].CommandTopic.Should().Be($"device/{id}/set");
        }
        Numbers(restarted.TryGetDiscoveredDevice("stable-device", out var discovered) ? discovered! : throw new InvalidOperationException())
            .Should().Contain(new Dictionary<string, int> { ["a"] = 1, ["c"] = 2, ["b"] = 3 });
    }

    [Fact]
    public async Task DiscoveryPathAssignsAndPublishesStableNumbers()
    {
        var sink = Substitute.For<IDeviceEventSink>();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns(LoneReplica.Granting());
        LoneReplica.UseMqtt(host);
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(sink);
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(), LoneReplica.Config(), host);
        await LoneReplica.StartAsync(plugin);
        TypedDiscoveredDevice? latest = null;
        sink.When(s => s.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()))
            .Do(call => latest = (TypedDiscoveredDevice)call[0]);
        string Config(string id) => System.Text.Json.JsonSerializer.Serialize(new
        {
            unique_id = id,
            state_topic = $"device/{id}/state",
            command_topic = $"device/{id}/set",
            device = new { identifiers = new[] { "stable-device" }, name = "Switches" }
        });

        await plugin.ProcessDiscoveryMessageAsync("switch", "", "a", Config("a"), default);
        await plugin.ProcessDiscoveryMessageAsync("switch", "", "c", Config("c"), default);
        await plugin.ProcessDiscoveryMessageAsync("switch", "", "b", Config("b"), default);
        Numbers(latest!).Should().Contain(new Dictionary<string, int> { ["a"] = 1, ["c"] = 2, ["b"] = 3 });
    }

    [Fact]
    public async Task RetainedReplayBuffersSortsPersistsAndPublishesOnce()
    {
        var settings = new RecordingSettings();
        var sink = Substitute.For<IDeviceEventSink>();
        var discovered = DiscoveryRecorder.AttachTo(sink);
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns(LoneReplica.Granting());
        LoneReplica.UseMqtt(host);
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(sink);
        host.TryGet<ISettingsStoreAccess>().Returns(settings);
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(), new Dictionary<string, string> { ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "0.05" }, host);
        await LoneReplica.StartAsync(plugin);

        foreach (var id in new[] { "b", "c", "a" })
            await plugin.ProcessMessageAsync($"homeassistant/switch/{id}/config", Config(id, id), retained: true, default);
        await discovered.WhenCountAsync(1);

        await sink.Received(1).DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>());
        var map = HaChannelNumberMap.Deserialize(settings.Value);
        map.ForDevice("stable-device").Should().Contain(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2, ["c"] = 3 });
    }

    [Fact]
    public async Task RetainedReplayUsesFakeTimeToSettleAndSortNumbers()
    {
        var settings = new RecordingSettings();
        var sink = Substitute.For<IDeviceEventSink>();
        var discovered = DiscoveryRecorder.AttachTo(sink);
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns(LoneReplica.Granting());
        LoneReplica.UseMqtt(host);
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(sink);
        host.TryGet<ISettingsStoreAccess>().Returns(settings);
        var clock = new ManualTimeProvider();
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(), new Dictionary<string, string> { ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "2" }, host, clock);
        await LoneReplica.StartAsync(plugin);

        foreach (var id in new[] { "b", "c", "a" })
            await plugin.ProcessMessageAsync($"homeassistant/switch/{id}/config", Config(id, id), retained: true, default);
        await Task.Yield();
        await sink.DidNotReceive().DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>());
        clock.Advance(TimeSpan.FromSeconds(3));
        await discovered.WhenCountAsync(1);

        Numbers(discovered.Devices[^1]).Should().Contain(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2, ["c"] = 3 });
    }

    [Fact]
    public async Task RetainedSettleSecondsAreParsedInvariantlyUnderDecimalCommaCulture()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("pl-PL");
        try
        {
            var sink = Substitute.For<IDeviceEventSink>();
            var discovered = DiscoveryRecorder.AttachTo(sink);
            var host = Substitute.For<IPluginHostServices>();
            host.TryGet<IPluginConnectionOwnership>().Returns(LoneReplica.Granting());
            LoneReplica.UseMqtt(host);
            host.Logger.Returns(NullLogger.Instance);
            host.DeviceEvents.Returns(sink);
            host.TryGet<ISettingsStoreAccess>().Returns(new RecordingSettings());
            var clock = new ManualTimeProvider();
            var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(),
                new Dictionary<string, string> { ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "0.5", ["RetainedConfigSettleMaximumSeconds"] = "5.5" }, host, clock);
            await LoneReplica.StartAsync(plugin);

            foreach (var id in new[] { "b", "c", "a" })
                await plugin.ProcessMessageAsync($"homeassistant/switch/{id}/config", Config(id, id), retained: true, default);
            await Task.Yield();
            await sink.DidNotReceive().DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>());
            clock.Advance(TimeSpan.FromSeconds(1));

            await discovered.WhenCountAsync(1);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetainedBurstPublishesOneCompleteDevice(bool knownMap)
    {
        var settings = new RecordingSettings();
        if (knownMap)
        {
            var map = new HaChannelNumberMap();
            map.GetOrAssign("stable-device", "a");
            settings.Value = map.Serialize();
        }
        var sink = Substitute.For<IDeviceEventSink>();
        var discovered = DiscoveryRecorder.AttachTo(sink);
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns(LoneReplica.Granting());
        LoneReplica.UseMqtt(host);
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(sink);
        host.TryGet<ISettingsStoreAccess>().Returns(settings);
        var clock = new ManualTimeProvider();
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(), new Dictionary<string, string> { ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "2" }, host, clock);
        await LoneReplica.StartAsync(plugin);

        foreach (var id in new[] { "a", "b", "c" })
            await plugin.ProcessMessageAsync($"homeassistant/switch/{id}/config", Config(id, id), retained: true, default);
        clock.Advance(TimeSpan.FromSeconds(3));
        await discovered.WhenCountAsync(1);

        await sink.Received(1).DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>());
        Numbers(discovered.Devices[^1]).Keys.Should().BeEquivalentTo("a", "b", "c");
    }

    [Fact]
    public async Task RetainedComponentAfterSettlePublishesUpdatedDevice()
    {
        var sink = Substitute.For<IDeviceEventSink>();
        var discovered = DiscoveryRecorder.AttachTo(sink);
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns(LoneReplica.Granting());
        LoneReplica.UseMqtt(host);
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(sink);
        var clock = new ManualTimeProvider();
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(), new Dictionary<string, string> { ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "2" }, host, clock);
        await LoneReplica.StartAsync(plugin);
        await plugin.ProcessMessageAsync("homeassistant/switch/a/config", Config("a", "a"), retained: true, default);
        clock.Advance(TimeSpan.FromSeconds(3));
        await discovered.WhenCountAsync(1);
        await plugin.ProcessMessageAsync("homeassistant/switch/b/config", Config("b", "b"), retained: true, default);
        clock.Advance(TimeSpan.FromSeconds(3));
        await discovered.WhenCountAsync(2);
        discovered.Devices.Should().HaveCount(2);
        Numbers(discovered.Devices[^1]).Should().ContainKeys("a", "b");
    }

    [Fact]
    public async Task StopDuringRetainedBurstCancelsWithoutPublishing()
    {
        Assert.SkipWhen(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("REEVE_RUN_MACHINE_SPEED_TESTS")), "Timing-flaky under load; set REEVE_RUN_MACHINE_SPEED_TESTS=1 to run.");
        var sink = Substitute.For<IDeviceEventSink>();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns(LoneReplica.Granting());
        LoneReplica.UseMqtt(host);
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(sink);
        var clock = new ManualTimeProvider();
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(), new Dictionary<string, string> { ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "2" }, host, clock);
        await LoneReplica.StartAsync(plugin);
        await plugin.ProcessMessageAsync("homeassistant/switch/a/config", Config("a", "a"), retained: true, default);

        await plugin.StopAsync(default);
        clock.Advance(TimeSpan.FromSeconds(3));
        await Task.Yield();

        await sink.DidNotReceive().DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RetainedFlushFailureForOneDeviceDoesNotBlockFollowingDevices()
    {
        var sink = Substitute.For<IDeviceEventSink>();
        var discovered = DiscoveryRecorder.AttachTo(sink, refuse: device => device.SourceId == "broken");
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns(LoneReplica.Granting());
        LoneReplica.UseMqtt(host);
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(sink);
        var clock = new ManualTimeProvider();
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(), new Dictionary<string, string> { ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "2" }, host, clock);
        await LoneReplica.StartAsync(plugin);
        string Config(string id) => System.Text.Json.JsonSerializer.Serialize(new { unique_id = id, state_topic = $"{id}/state", device = new { identifiers = new[] { id }, name = id } });
        await plugin.ProcessMessageAsync("homeassistant/sensor/a/config", Config("broken"), retained: true, default);
        await plugin.ProcessMessageAsync("homeassistant/sensor/b/config", Config("good"), retained: true, default);

        clock.Advance(TimeSpan.FromSeconds(3));
        await discovered.WhenCountAsync(1);

        discovered.Devices.Select(device => device.SourceId).Should().Equal("good");
        await sink.Received(1).DeviceDiscoveredAsync(Arg.Is<TypedDiscoveredDevice>(device => device.SourceId == "good"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RetainedNewEntityKeepsExistingMapAndLiveEntityGetsNextNumber()
    {
        var settings = new RecordingSettings();
        var sink = Substitute.For<IDeviceEventSink>();
        var discovered = DiscoveryRecorder.AttachTo(sink);
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns(LoneReplica.Granting());
        LoneReplica.UseMqtt(host);
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(sink);
        host.TryGet<ISettingsStoreAccess>().Returns(settings);
        var clock = new ManualTimeProvider();
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(), new Dictionary<string, string> { ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "2" }, host, clock);
        await LoneReplica.StartAsync(plugin);
        await plugin.ProcessDiscoveryMessageAsync("switch", "", "b", Config("b", "b"), default);
        await plugin.ProcessMessageAsync("homeassistant/switch/a/config", Config("a", "a"), retained: true, default);
        await plugin.ProcessMessageAsync("homeassistant/switch/live/config", Config("live", "live"), retained: false, default);
        clock.Advance(TimeSpan.FromSeconds(3));
        await discovered.WhenCountAsync(2);

        var map = HaChannelNumberMap.Deserialize(settings.Value);
        map.ForDevice("stable-device").Should().Contain(new Dictionary<string, int> { ["b"] = 1, ["a"] = 2, ["live"] = 3 });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_device_whose_channel_numbers_cannot_be_saved_is_published_once_they_are_saved(bool retained)
    {
        var settings = new RecordingSettings { FailSaves = true };
        var connection = Substitute.For<IMqttConnection>();
        connection.IsConnected.Returns(true);
        var subscribed = new List<string>();
        connection.When(c => c.SubscribeAsync(Arg.Any<MqttSubscription>(), Arg.Any<CancellationToken>()))
            .Do(call => { lock (subscribed) subscribed.Add(((MqttSubscription)call[0]).TopicFilter); });
        var mqtt = Substitute.For<IMqttBroker>();
        mqtt.Open(Arg.Any<MqttConnectionOptions>()).Returns(connection);
        var sink = Substitute.For<IDeviceEventSink>();
        var discovered = DiscoveryRecorder.AttachTo(sink);
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns(LoneReplica.Granting());
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(sink);
        host.TryGet<ISettingsStoreAccess>().Returns(settings);
        host.TryGet<IMqttBroker>().Returns(mqtt);
        var clock = new ManualTimeProvider();
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(), LoneReplica.Config(), host, clock);
        await LoneReplica.StartAsync(plugin);

        await plugin.ProcessMessageAsync("homeassistant/switch/relay/config", System.Text.Json.JsonSerializer.Serialize(new
        {
            unique_id = "relay-id", state_topic = "device/relay/state", command_topic = "device/relay/set",
            device = new { identifiers = new[] { "stable-device" }, name = "Relay" }
        }), retained, default);
        if (retained) clock.Advance(TimeSpan.FromSeconds(2));
        await clock.WhenAnyTimerArmedAsync();
        clock.Advance(TimeSpan.FromMilliseconds(100));
        await clock.WhenAnyTimerArmedAsync();
        settings.SaveAttempts.Should().Be(2);

        lock (subscribed) subscribed.Should().Contain("device/relay/state");
        discovered.Devices.Should().BeEmpty("a channel number that is not stored could change after a failover");

        settings.FailSaves = false;
        clock.Advance(TimeSpan.FromMilliseconds(200));
        await discovered.WhenCountAsync(1);

        HaChannelNumberMap.Deserialize(settings.Value).ForDevice("stable-device").Should().ContainKey("relay-id");
    }

    [Fact]
    public async Task PluginRestartLoadsTheValueWrittenToSettingsStore()
    {
        var settings = new RecordingSettings();
        var instanceId = Guid.NewGuid();
        TypedDiscoveredDevice? latest = null;
        var sink = Substitute.For<IDeviceEventSink>();
        sink.When(s => s.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()))
            .Do(call => latest = (TypedDiscoveredDevice)call[0]);
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns(LoneReplica.Granting());
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(sink);
        host.TryGet<ISettingsStoreAccess>().Returns(settings);
        var mqtt = Substitute.For<IMqttBroker>();
        var connection = Substitute.For<IMqttConnection>();
        connection.IsConnected.Returns(true);
        mqtt.Open(Arg.Any<MqttConnectionOptions>()).Returns(connection);
        host.TryGet<IMqttBroker>().Returns(mqtt);

        var first = new HaMqttDiscoveryPlugin(instanceId, LoneReplica.Config(), host);
        await LoneReplica.StartAsync(first);
        await first.ProcessDiscoveryMessageAsync("switch", "", "relay", Config("relay-id", "relay"), default);
        await first.StopAsync(default);
        settings.Value.Should().NotBeNullOrWhiteSpace();

        var restarted = new HaMqttDiscoveryPlugin(instanceId, LoneReplica.Config(), host);
        await LoneReplica.StartAsync(restarted);
        await restarted.ProcessDiscoveryMessageAsync("switch", "", "relay", Config("relay-id", "relay"), default);
        ((DiscoveredSwitchDevice)latest!).Channels.Single().Index.Should().Be(1);
        await restarted.StopAsync(default);
    }

    [Fact]
    public async Task A_device_that_a_late_save_by_another_writer_renumbers_is_refused_instead_of_published_with_its_old_numbers()
    {
        var settings = new RecordingSettings();
        var instanceId = Guid.NewGuid();
        var previous = new HaMqttDiscoveryPlugin(instanceId, LoneReplica.Config(), LoneReplica.Host(Substitute.For<IDeviceEventSink>(), settings));
        var holderSink = Substitute.For<IDeviceEventSink>();
        var published = DiscoveryRecorder.AttachTo(holderSink);
        var holder = new HaMqttDiscoveryPlugin(instanceId, LoneReplica.Config(), LoneReplica.Host(holderSink, settings));
        await LoneReplica.StartAsync(previous);
        await LoneReplica.StartAsync(holder);

        await previous.ProcessDiscoveryMessageAsync("switch", "", "late", Config("late-id", "late"), default);
        await holder.ProcessDiscoveryMessageAsync("switch", "", "relay", Config("relay-id", "relay"), default);

        HaChannelNumberMap.Deserialize(settings.Value).ForDevice("stable-device")
            .Should().Contain(new Dictionary<string, int> { ["late-id"] = 1, ["relay-id"] = 2 });
        published.Devices.Should().BeEmpty("the device was built with channel 1 for relay-id, while the saved map gives it 2");
        holder.GetHealth().Should().Match<PluginHealthReport>(report =>
            report.Status == PluginHealthStatus.Degraded && report.Message != null && report.Message.StartsWith("1 device(s) were renumbered by another writer of the channel map"));

        await holder.ProcessDiscoveryMessageAsync("switch", "", "second", Config("second-id", "second"), default);
        published.Devices.Should().BeEmpty("a renumbered device stays refused until it is rebuilt from the saved numbers");
        await holder.Invoking(plugin => plugin.SendDeviceCommandAsync("stable-device", "set", """{"state":"ON"}""", default))
            .Should().ThrowAsync<KeyNotFoundException>();

        await holder.StopAsync(default);
        await LoneReplica.StartAsync(holder);
        await holder.ProcessDiscoveryMessageAsync("switch", "", "relay", Config("relay-id", "relay"), default);
        Numbers(published.Devices.Should().ContainSingle().Subject).Should().Equal(new Dictionary<string, int> { ["relay-id"] = 2 });
        holder.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_retained_device_that_a_late_save_by_another_writer_renumbers_is_refused_at_its_flush()
    {
        var settings = new RecordingSettings();
        var instanceId = Guid.NewGuid();
        var previous = new HaMqttDiscoveryPlugin(instanceId, LoneReplica.Config(), LoneReplica.Host(Substitute.For<IDeviceEventSink>(), settings));
        var holderSink = Substitute.For<IDeviceEventSink>();
        var published = DiscoveryRecorder.AttachTo(holderSink);
        var clock = new ManualTimeProvider();
        var holder = new HaMqttDiscoveryPlugin(instanceId, new Dictionary<string, string> { ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "2" },
            LoneReplica.Host(holderSink, settings), clock);
        await LoneReplica.StartAsync(previous);
        await LoneReplica.StartAsync(holder);

        await holder.ProcessMessageAsync("homeassistant/switch/relay/config", Config("relay-id", "relay"), retained: true, default);
        await holder.ProcessMessageAsync("homeassistant/sensor/witness/config", System.Text.Json.JsonSerializer.Serialize(new
        {
            unique_id = "witness-id", state_topic = "witness/state", device = new { identifiers = new[] { "witness-device" }, name = "Witness" }
        }), retained: true, default);
        await previous.ProcessDiscoveryMessageAsync("switch", "", "late", Config("late-id", "late"), default);
        clock.Advance(TimeSpan.FromSeconds(3));
        await published.WhenCountAsync(1);

        HaChannelNumberMap.Deserialize(settings.Value).ForDevice("stable-device")
            .Should().Contain(new Dictionary<string, int> { ["late-id"] = 1, ["relay-id"] = 2 });
        published.Devices.Select(device => device.SourceId).Should().Equal("witness-device");
        holder.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
    }

    [Fact]
    public async Task A_published_device_that_a_late_save_by_another_writer_renumbers_drops_its_topics_and_refuses_its_commands()
    {
        var settings = new RecordingSettings();
        var instanceId = Guid.NewGuid();
        var previous = new HaMqttDiscoveryPlugin(instanceId, LoneReplica.Config(), LoneReplica.Host(Substitute.For<IDeviceEventSink>(), settings));
        var holderSink = Substitute.For<IDeviceEventSink>();
        var published = DiscoveryRecorder.AttachTo(holderSink);
        var connection = Substitute.For<IMqttConnection>();
        connection.IsConnected.Returns(true);
        var unsubscribed = new List<string>();
        connection.When(c => c.UnsubscribeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => { lock (unsubscribed) unsubscribed.Add((string)call[0]); });
        var mqtt = Substitute.For<IMqttBroker>();
        mqtt.Open(Arg.Any<MqttConnectionOptions>()).Returns(connection);
        var holder = new HaMqttDiscoveryPlugin(instanceId, LoneReplica.Config(), LoneReplica.Host(holderSink, settings, mqtt: mqtt));
        await LoneReplica.StartAsync(previous);
        await LoneReplica.StartAsync(holder);

        await holder.ProcessDiscoveryMessageAsync("switch", "", "relay", Config("relay-id", "relay"), default);
        await holder.SendDeviceCommandAsync("stable-device", "set", """{"state":"ON"}""", default);
        await previous.ProcessDiscoveryMessageAsync("switch", "", "late", Config("late-id", "late"), default);
        await holder.ProcessDiscoveryMessageAsync("switch", "", "second", Config("second-id", "second"), default);

        HaChannelNumberMap.Deserialize(settings.Value).ForDevice("stable-device")
            .Should().Equal(new Dictionary<string, int> { ["relay-id"] = 1, ["late-id"] = 2, ["second-id"] = 3 });
        Numbers(published.Devices.Should().ContainSingle().Subject).Should().Equal(new Dictionary<string, int> { ["relay-id"] = 1 });
        lock (unsubscribed) unsubscribed.Should().Contain(["device/relay/state", "device/second/state"]);
        await holder.Invoking(plugin => plugin.SendDeviceCommandAsync("stable-device", "set", """{"state":"ON"}""", default))
            .Should().ThrowAsync<KeyNotFoundException>();
        holder.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
    }

    [Fact]
    public async Task Numbers_kept_from_an_earlier_tenure_that_another_writer_moved_refuse_nothing_and_the_device_is_built_with_the_saved_ones()
    {
        var settings = new RecordingSettings();
        var holderSink = Substitute.For<IDeviceEventSink>();
        var published = DiscoveryRecorder.AttachTo(holderSink);
        var holder = new HaMqttDiscoveryPlugin(Guid.NewGuid(), LoneReplica.Config(), LoneReplica.Host(holderSink, settings));
        await LoneReplica.StartAsync(holder);
        await holder.ProcessDiscoveryMessageAsync("switch", "", "relay", Config("relay-id", "relay"), default);
        await holder.StopAsync(default);
        await LoneReplica.StartAsync(holder);

        var moved = new HaChannelNumberMap();
        moved.GetOrAssign("stable-device", "late-id");
        moved.GetOrAssign("stable-device", "relay-id");
        settings.Value = moved.Serialize();
        await holder.ProcessDiscoveryMessageAsync("switch", "", "other", Config("other-id", "other", "other-device"), default);
        await holder.ProcessDiscoveryMessageAsync("switch", "", "relay", Config("relay-id", "relay"), default);

        holder.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        Numbers(published.Devices[^1]).Should().Equal(new Dictionary<string, int> { ["relay-id"] = 2 });
    }

    [Fact]
    public async Task A_save_by_another_writer_that_leaves_the_holders_numbers_alone_does_not_refuse_its_device()
    {
        var settings = new RecordingSettings();
        var instanceId = Guid.NewGuid();
        var previous = new HaMqttDiscoveryPlugin(instanceId, LoneReplica.Config(), LoneReplica.Host(Substitute.For<IDeviceEventSink>(), settings));
        var holderSink = Substitute.For<IDeviceEventSink>();
        var published = DiscoveryRecorder.AttachTo(holderSink);
        var holder = new HaMqttDiscoveryPlugin(instanceId, LoneReplica.Config(), LoneReplica.Host(holderSink, settings));
        await LoneReplica.StartAsync(previous);
        await LoneReplica.StartAsync(holder);

        await holder.ProcessDiscoveryMessageAsync("switch", "", "relay", Config("relay-id", "relay"), default);
        await previous.ProcessDiscoveryMessageAsync("switch", "", "late", Config("late-id", "late", "other-device"), default);
        await holder.ProcessDiscoveryMessageAsync("switch", "", "second", Config("second-id", "second"), default);

        var stored = HaChannelNumberMap.Deserialize(settings.Value);
        stored.ForDevice("stable-device").Should().Equal(new Dictionary<string, int> { ["relay-id"] = 1, ["second-id"] = 2 });
        stored.ForDevice("other-device").Should().Equal(new Dictionary<string, int> { ["late-id"] = 1 });
        published.Devices.Should().HaveCount(2);
        Numbers(published.Devices[^1]).Should().Equal(new Dictionary<string, int> { ["relay-id"] = 1, ["second-id"] = 2 });
        holder.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    private static string Config(string uniqueId, string id, string deviceId = "stable-device") => System.Text.Json.JsonSerializer.Serialize(new
    {
        unique_id = uniqueId, state_topic = $"device/{id}/state", command_topic = $"device/{id}/set",
        device = new { identifiers = new[] { deviceId }, name = "Relay" }
    });
}

public class HaMqttRedescribeTests
{
    private static async Task<(HaMqttDiscoveryPlugin Plugin, IDeviceEventSink Sink)> PluginAsync()
    {
        var sink = Substitute.For<IDeviceEventSink>();
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(), LoneReplica.Config(), LoneReplica.Host(sink));
        await LoneReplica.StartAsync(plugin);
        return (plugin, sink);
    }

    private static string Config(string name) => System.Text.Json.JsonSerializer.Serialize(new
    {
        name,
        state_topic = $"{name}/state",
        device = new { identifiers = new[] { "device-1" }, name = $"Device {name}" }
    });

    [Fact]
    public async Task Redescribe_EqualsDiscovery()
    {
        var (plugin, sink) = await PluginAsync();
        TypedDiscoveredDevice? discovered = null;
        sink.When(x => x.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()))
            .Do(call => discovered = (TypedDiscoveredDevice)call[0]);
        await plugin.ProcessDiscoveryMessageAsync("switch", "", "relay", Config("Relay"), default);
        var result = await plugin.RedescribeDeviceAsync("device-1", new RedescribeOptions(), default);
        discovered.Should().NotBeNull();
        ((RedescribeResult.Described)result).Devices.Single().Should().BeEquivalentTo(discovered);
    }

    [Fact]
    public async Task Redescribe_ReflectsChange()
    {
        var (plugin, _) = await PluginAsync();
        await plugin.ProcessDiscoveryMessageAsync("switch", "", "relay", Config("Relay"), default);
        await plugin.ProcessDiscoveryMessageAsync("switch", "", "relay", Config("Updated Relay"), default);
        var result = await plugin.RedescribeDeviceAsync("device-1", new RedescribeOptions(), default);
        ((RedescribeResult.Described)result).Devices.Single().FriendlyName.Should().Be("Device Updated Relay");
    }

    [Fact]
    public async Task RedescribeDuringRetainedBurstReturnsNotReady()
    {
        var (plugin, _) = await PluginAsync();
        await plugin.ProcessDiscoveryMessageAsync("switch", "", "relay", Config("Relay"), default);
        await plugin.ProcessMessageAsync("homeassistant/switch/relay/config", Config("Updated Relay"), retained: true, default);

        (await plugin.RedescribeDeviceAsync("device-1", new RedescribeOptions(), default))
            .Should().BeOfType<RedescribeResult.NotSupported>();
    }

    [Fact]
    public async Task Redescribe_UnknownDevice()
    {
        var (plugin, _) = await PluginAsync();
        await plugin.ProcessDiscoveryMessageAsync("switch", "", "relay", Config("Relay"), default);
        (await plugin.RedescribeDeviceAsync("unknown", new RedescribeOptions(), default)).Should().BeOfType<RedescribeResult.Unreachable>();
    }

    [Fact]
    public async Task Redescribe_NotReady()
    {
        (await (await PluginAsync()).Plugin.RedescribeDeviceAsync("unknown", new RedescribeOptions(), default)).Should().BeOfType<RedescribeResult.NotSupported>();
    }
}
