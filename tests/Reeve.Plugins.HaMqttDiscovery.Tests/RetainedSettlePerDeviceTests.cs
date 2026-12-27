using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.HaMqttDiscovery;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public class RetainedSettlePerDeviceTests
{
    private static TimeSpan Seconds(double value) => TimeSpan.FromSeconds(value);

    private static string Switch(string id) => System.Text.Json.JsonSerializer.Serialize(new
    {
        unique_id = id, state_topic = $"relay/{id}/state", command_topic = $"relay/{id}/set",
        device = new { identifiers = new[] { "relay" }, name = "Relay" }
    });

    private static string Sensor(string device) => System.Text.Json.JsonSerializer.Serialize(new
    {
        unique_id = device, state_topic = $"{device}/state",
        device = new { identifiers = new[] { device }, name = device }
    });

    private static Dictionary<string, int> Numbers(TypedDiscoveredDevice device) =>
        ((DiscoveredSwitchDevice)device).Channels.ToDictionary(c => c.SourceId!, c => c.Index);

    private static (HaMqttDiscoveryPlugin Plugin, DiscoveryRecorder Discovered) Build(ManualTimeProvider clock, Refusals? refusals = null)
    {
        var sink = Substitute.For<IDeviceEventSink>();
        var discovered = DiscoveryRecorder.AttachTo(sink, refuse: device => refusals?.Refuse(device) == true);
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(sink);
        host.TryGet<ISettingsStoreAccess>().Returns(new RecordingSettings());
        host.TryGet<IPluginConnectionOwnership>().Returns((IPluginConnectionOwnership?)null);
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(), new Dictionary<string, string>
        {
            ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "2", ["RetainedConfigSettleMaximumSeconds"] = "5"
        }, host, clock);
        return (plugin, discovered);
    }

    [Fact]
    public Task A_device_failing_past_the_burst_maximum_does_not_flush_another_device_before_it_settles() => Task.Run(FailingDeviceScenarioAsync);

    private static async Task FailingDeviceScenarioAsync()
    {
        var clock = new ManualTimeProvider();
        var refusals = new Refusals(clock, "broken");
        var (plugin, discovered) = Build(clock, refusals);

        await plugin.ProcessMessageAsync("homeassistant/sensor/broken/config", Sensor("broken"), retained: true, default);
        clock.Advance(Seconds(2));
        await refusals.WhenRefusedAsync(clock.GetUtcNow());
        await clock.WhenAnyTimerArmedAsync();
        clock.Advance(Seconds(10));
        await refusals.WhenRefusedAsync(clock.GetUtcNow());
        await clock.WhenAnyTimerArmedAsync();

        await plugin.ProcessMessageAsync("homeassistant/switch/c/config", Switch("c"), retained: true, default);
        clock.IsArmedAt(clock.GetUtcNow() + Seconds(2)).Should().BeTrue("the new device waits for its quiet period, not for the failing device's past burst maximum");
        clock.Advance(Seconds(0.5));
        await refusals.WhenRefusedAsync(clock.GetUtcNow());
        foreach (var id in new[] { "a", "b" })
            await plugin.ProcessMessageAsync($"homeassistant/switch/{id}/config", Switch(id), retained: true, default);
        clock.Advance(Seconds(3));
        await discovered.WhenCountAsync(1);

        await clock.WhenAnyTimerArmedAsync();
        clock.Advance(Seconds(60));
        await refusals.WhenRefusedAsync(clock.GetUtcNow());
        await clock.WhenAnyTimerArmedAsync();

        discovered.Devices.Should().ContainSingle(device => device.SourceId == "relay")
            .Which.Should().Match<TypedDiscoveredDevice>(device =>
                Numbers(device).Count == 3 && Numbers(device)["a"] == 1 && Numbers(device)["b"] == 2 && Numbers(device)["c"] == 3);
    }

    [Fact]
    public Task Another_devices_burst_maximum_does_not_flush_a_device_before_it_settles() => Task.Run(ChattyDeviceScenarioAsync);

    private static async Task ChattyDeviceScenarioAsync()
    {
        var clock = new ManualTimeProvider();
        var (plugin, discovered) = Build(clock);

        for (var i = 0; i < 4; i++)
        {
            await plugin.ProcessMessageAsync("homeassistant/sensor/chatty/config", Sensor("chatty"), retained: true, default);
            clock.Advance(Seconds(1));
        }
        await plugin.ProcessMessageAsync("homeassistant/sensor/chatty/config", Sensor("chatty"), retained: true, default);
        await plugin.ProcessMessageAsync("homeassistant/switch/c/config", Switch("c"), retained: true, default);
        clock.Advance(Seconds(1));
        await discovered.WhenCountAsync(1);

        await plugin.ProcessMessageAsync("homeassistant/switch/a/config", Switch("a"), retained: true, default);
        clock.Advance(Seconds(3));
        await discovered.WhenCountAsync(2);

        discovered.Devices.Select(device => device.SourceId).Should().Equal("chatty", "relay");
        Numbers(discovered.Devices[1]).Should().Equal(new Dictionary<string, int> { ["a"] = 1, ["c"] = 2 });
    }

    [Fact]
    public Task A_device_removed_while_its_failing_flush_is_in_flight_leaves_the_burst() => Task.Run(RemovedMidFlushScenarioAsync);

    private static async Task RemovedMidFlushScenarioAsync()
    {
        var gate = new TaskCompletionSource();
        var laterFlush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = Substitute.For<IDeviceEventSink>();
        sink.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                if (((TypedDiscoveredDevice)call[0]).SourceId == "later") laterFlush.SetResult();
                if (((TypedDiscoveredDevice)call[0]).SourceId != "gone") return;
                await gate.Task;
                throw new OperationCanceledException();
            });
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(sink);
        host.TryGet<ISettingsStoreAccess>().Returns(new RecordingSettings());
        host.TryGet<IPluginConnectionOwnership>().Returns((IPluginConnectionOwnership?)null);
        var clock = new ManualTimeProvider();
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(), new Dictionary<string, string>
        {
            ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "2", ["RetainedConfigSettleMaximumSeconds"] = "5"
        }, host, clock);

        await plugin.ProcessMessageAsync("homeassistant/sensor/kept/config", Sensor("kept"), retained: false, default);
        await plugin.ProcessMessageAsync("homeassistant/sensor/gone/config", Sensor("gone"), retained: true, default);
        clock.Advance(Seconds(2));
        await sink.Received(2).DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>());
        var removal = plugin.ProcessMessageAsync("homeassistant/sensor/gone/config", "{}", retained: false, default);
        gate.SetResult();
        await removal;
        await plugin.ProcessMessageAsync("homeassistant/sensor/later/config", Sensor("later"), retained: true, default);
        clock.Advance(Seconds(2));
        await laterFlush.Task.WaitAsync(Seconds(5));

        var described = await plugin.RedescribeDeviceAsync("gone", new RedescribeOptions(), default);
        described.Should().BeOfType<RedescribeResult.Unreachable>(described.ToString());
    }

    private sealed class Refusals(TimeProvider clock, string deviceId)
    {
        private readonly List<DateTimeOffset> refusedAt = [];
        private readonly List<(DateTimeOffset At, TaskCompletionSource Signal)> waiters = [];

        public bool Refuse(TypedDiscoveredDevice device)
        {
            if (device.SourceId != deviceId) return false;
            var now = clock.GetUtcNow();
            TaskCompletionSource[] reached;
            lock (refusedAt)
            {
                refusedAt.Add(now);
                reached = waiters.Where(w => now >= w.At).Select(w => w.Signal).ToArray();
                waiters.RemoveAll(w => now >= w.At);
            }
            foreach (var signal in reached) signal.TrySetResult();
            return true;
        }

        public Task WhenRefusedAsync(DateTimeOffset atOrAfter)
        {
            lock (refusedAt)
            {
                if (refusedAt.Any(at => at >= atOrAfter)) return Task.CompletedTask;
                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiters.Add((atOrAfter, signal));
                return signal.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }
}
