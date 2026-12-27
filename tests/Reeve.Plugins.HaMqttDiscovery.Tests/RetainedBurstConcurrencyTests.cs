using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.HaMqttDiscovery;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public class RetainedBurstConcurrencyTests
{
    private static string Sw(string id) => System.Text.Json.JsonSerializer.Serialize(new
    {
        unique_id = id, state_topic = $"device/{id}/state", command_topic = $"device/{id}/set",
        device = new { identifiers = new[] { "stable-device" }, name = "Relay" }
    });

    private static string OtherDevice() => System.Text.Json.JsonSerializer.Serialize(new
    {
        unique_id = "other", state_topic = "other/state",
        device = new { identifiers = new[] { "other-device" }, name = "Other" }
    });

    private static string KnownMap(params string[] ids)
    {
        var map = new HaChannelNumberMap();
        foreach (var id in ids) map.GetOrAssign("stable-device", id);
        return map.Serialize();
    }

    private static HashSet<string> Channels(TypedDiscoveredDevice d) =>
        ((DiscoveredSwitchDevice)d).Channels.Select(c => c.SourceId!).ToHashSet();

    private static (HaMqttDiscoveryPlugin Plugin, List<TypedDiscoveredDevice> Published) Build(
        ProbeSettings? settings, ProbeClock clock, bool honourCancellation = false, string maximumSeconds = "30")
    {
        var published = new List<TypedDiscoveredDevice>();
        var sink = Substitute.For<IDeviceEventSink>();
        sink.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var ct = (CancellationToken)call[1];
                if (honourCancellation && ct.IsCancellationRequested) return Task.FromCanceled(ct);
                lock (published) published.Add((TypedDiscoveredDevice)call[0]);
                return Task.CompletedTask;
            });
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(sink);
        host.TryGet<ISettingsStoreAccess>().Returns(settings);
        host.TryGet<IPluginConnectionOwnership>().Returns((IPluginConnectionOwnership?)null);
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(),
            new Dictionary<string, string> { ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "2", ["RetainedConfigSettleMaximumSeconds"] = maximumSeconds }, host, clock);
        return (plugin, published);
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
    }

    [Fact]
    public async Task LiveConfigOfAnotherDeviceDoesNotSplitRetainedBurst()
    {
        var settings = new ProbeSettings { Value = KnownMap("a", "b", "c") };
        var clock = new ProbeClock();
        var (plugin, published) = Build(settings, clock);

        await plugin.ProcessMessageAsync("homeassistant/switch/a/config", Sw("a"), retained: true, default);
        await plugin.ProcessMessageAsync("homeassistant/switch/b/config", Sw("b"), retained: true, default);
        await plugin.ProcessMessageAsync("homeassistant/sensor/other/config", OtherDevice(), retained: false, default);
        await plugin.ProcessMessageAsync("homeassistant/switch/c/config", Sw("c"), retained: true, default);
        clock.Advance(TimeSpan.FromSeconds(3));
        await Eventually(() => { lock (published) return published.Count(d => d.SourceId == "stable-device") >= 2; });

        List<TypedDiscoveredDevice> stable;
        lock (published) stable = published.Where(d => d.SourceId == "stable-device").ToList();
        stable.Should().NotBeEmpty();
        stable.Should().OnlyContain(d => Channels(d).SetEquals(new[] { "a", "b", "c" }),
            "a known device must never be published with a subset of its channels");
    }

    [Fact]
    public async Task LiveConfigDuringFlushDoesNotPublishPartialDevice()
    {
        var settings = new ProbeSettings { Value = KnownMap("a", "b", "c") };
        var clock = new ProbeClock();
        var (plugin, published) = Build(settings, clock);
        foreach (var id in new[] { "a", "b", "c" })
            await plugin.ProcessMessageAsync($"homeassistant/switch/{id}/config", Sw(id), retained: true, default);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        settings.Gate = gate;
        clock.Advance(TimeSpan.FromSeconds(3));
        await Eventually(() => settings.GateTaken);
        settings.GateTaken.Should().BeTrue("the settle flush should be parked inside its first settings read");

        await plugin.ProcessMessageAsync("homeassistant/switch/a/config", Sw("a"), retained: false, default);
        gate.SetResult();
        await Eventually(() => { lock (published) return published.Count(d => d.SourceId == "stable-device") >= 2; });

        List<TypedDiscoveredDevice> stable;
        lock (published) stable = published.Where(d => d.SourceId == "stable-device").ToList();
        stable.Should().NotBeEmpty();
        stable.Should().OnlyContain(d => Channels(d).SetEquals(new[] { "a", "b", "c" }));
    }

    [Fact]
    public async Task StopAwaitsAndSwallowsCancellationOfInFlightRetainedFlush()
    {
        var settings = new ProbeSettings { Value = KnownMap("a") };
        var clock = new ProbeClock();
        var (plugin, published) = Build(settings, clock);
        await plugin.ProcessMessageAsync("homeassistant/switch/a/config", Sw("a"), retained: true, default);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        settings.Gate = gate;
        clock.Advance(TimeSpan.FromSeconds(3));
        await Eventually(() => settings.GateTaken);
        settings.GateTaken.Should().BeTrue("the settle task must be in its flush settings read before Stop");

        var failingTask = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var failingCts = new CancellationTokenSource();
        using var failureRegistration = failingCts.Token.Register(
            () => failingTask.TrySetException(new InvalidOperationException("simulated shutdown task failure")));
        plugin.RegisterRetainedSettleTask(failingTask.Task, failingCts);

        var stop = plugin.StopAsync(default);
        stop.IsCompleted.Should().BeFalse("Stop must be waiting for the in-flight settle flush");
        gate.SetResult();
        await stop;

        lock (published) published.Should().BeEmpty();
    }

    [Fact]
    public void Stop_succeeds_when_a_settle_ends_while_the_settles_are_being_cancelled()
    {
        var previous = SynchronizationContext.Current;
        var context = new QueueContext();
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var clock = new ProbeClock();
            var flushed = new List<string>();
            var buffer = new HaRetainedConfigBuffer(Guid.NewGuid(), NullLogger.Instance, clock,
                HaMqttDiscoverySettings.Read(new Dictionary<string, string> { ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "2" }),
                new HaIngestState(new HaChannelNumberMap(), "homeassistant"),
                (deviceId, _, _) =>
                {
                    flushed.Add(deviceId);
                    return Task.CompletedTask;
                },
                (_, _) => Task.CompletedTask);
            var cancelledFirst = new TaskCompletionSource();
            using var cancelledFirstCts = new CancellationTokenSource();
            using var settleEnds = cancelledFirstCts.Token.Register(() =>
            {
                RunWithoutStackForInlineContinuations(context.RunAll);
                cancelledFirst.SetResult();
            });
            buffer.RegisterSettleTask(cancelledFirst.Task, cancelledFirstCts);
            buffer.Defer("relay", new HaBufferedConfig("switch", "", "a", Sw("a")), retained: true, fromRetainedFlush: false);
            AdvanceOutside(clock, TimeSpan.FromSeconds(3));
            context.Pending.Should().BeGreaterThan(0, "the settle must end inside the stop");

            var stop = buffer.StopAsync();

            flushed.Should().Equal("relay");
            Sync(stop);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private static void RunWithoutStackForInlineContinuations(Action action)
    {
        Span<byte> used = stackalloc byte[1024];
        used.Clear();
        if (System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
            RunWithoutStackForInlineContinuations(action);
        else
            action();
        used.Clear();
    }

    [Fact]
    public void RetainedMessageDuringSettleDoesNotStrandBatch()
    {
        var previous = SynchronizationContext.Current;
        var context = new QueueContext();
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var clock = new ProbeClock();
            var (plugin, published) = Build(settings: null, clock, honourCancellation: true);

            Sync(plugin.ProcessMessageAsync("homeassistant/switch/a/config", Sw("a"), retained: true, default));
            AdvanceOutside(clock, TimeSpan.FromSeconds(3));
            context.Pending.Should().BeGreaterThan(0, "the settle continuation must be queued, not yet run");
            Sync(plugin.ProcessMessageAsync("homeassistant/switch/b/config", Sw("b"), retained: true, default));
            context.RunAll();
            for (var i = 0; i < 5; i++) { AdvanceOutside(clock, TimeSpan.FromSeconds(30)); context.RunAll(); }

            published.Should().ContainSingle(d => d.SourceId == "stable-device")
                .Which.Should().Match<TypedDiscoveredDevice>(d => Channels(d).SetEquals(new[] { "a", "b" }));
            Sync(plugin.RedescribeDeviceAsync("stable-device", new RedescribeOptions(), default).AsTask())
                .Should().BeOfType<RedescribeResult.Described>();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public async Task RemovalDuringRetainedBurstDoesNotRestoreQueuedComponent()
    {
        var clock = new ProbeClock();
        var (plugin, published) = Build(settings: null, clock);
        await plugin.ProcessMessageAsync("homeassistant/switch/a/config", Sw("a"), retained: true, default);
        await plugin.ProcessMessageAsync("homeassistant/switch/a/config", "{}", retained: false, default);
        clock.Advance(TimeSpan.FromSeconds(3));
        await Task.Delay(20);
        lock (published) published.Should().BeEmpty();
    }

    [Fact]
    public async Task DisposeAsyncCanBeCalledTwice()
    {
        var (plugin, _) = Build(settings: null, new ProbeClock());
        await plugin.DisposeAsync();
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task ContinuingRetainedTrafficSettlesAtMaximumAge()
    {
        var clock = new ProbeClock();
        var (plugin, published) = Build(settings: null, clock, maximumSeconds: "4");
        for (var i = 0; i < 4; i++)
        {
            await plugin.ProcessMessageAsync("homeassistant/switch/a/config", Sw("a"), retained: true, default);
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        await Eventually(() => { lock (published) return published.Count > 0; });
        lock (published) published.Should().ContainSingle();
    }

    private static void Sync(Task task)
    {
        task.IsCompleted.Should().BeTrue("the probe drives everything synchronously");
        task.GetAwaiter().GetResult();
    }

    private static T Sync<T>(Task<T> task)
    {
        task.IsCompleted.Should().BeTrue("the probe drives everything synchronously");
        return task.GetAwaiter().GetResult();
    }

    private static void AdvanceOutside(ProbeClock clock, TimeSpan by)
    {
        var current = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { clock.Advance(by); }
        finally { SynchronizationContext.SetSynchronizationContext(current); }
    }

    private sealed class QueueContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();
        public int Pending { get { lock (_queue) return _queue.Count; } }
        public override void Post(SendOrPostCallback d, object? state) { lock (_queue) _queue.Enqueue((d, state)); }
        public void RunAll()
        {
            while (true)
            {
                (SendOrPostCallback Callback, object? State) item;
                lock (_queue) { if (_queue.Count == 0) return; item = _queue.Dequeue(); }
                item.Callback(item.State);
            }
        }
    }

    internal sealed class ProbeClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        private readonly List<Timer> _timers = [];
        public override DateTimeOffset GetUtcNow() => _now;
        public override long GetTimestamp() => _now.UtcTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state, dueTime, period);
            lock (_timers) _timers.Add(timer);
            return timer;
        }
        public void Advance(TimeSpan amount)
        {
            _now += amount;
            Timer[] snapshot;
            lock (_timers) snapshot = _timers.ToArray();
            foreach (var timer in snapshot) timer.FireIfDue(_now);
        }
        private sealed class Timer(ProbeClock clock, TimerCallback callback, object? state, TimeSpan due, TimeSpan period) : ITimer
        {
            private DateTimeOffset? _dueAt = due == Timeout.InfiniteTimeSpan ? null : clock._now + due;
            private TimeSpan _interval = period;
            public bool Change(TimeSpan nextDueTime, TimeSpan nextPeriod) { _dueAt = nextDueTime == Timeout.InfiniteTimeSpan ? null : clock._now + nextDueTime; _interval = nextPeriod; return true; }
            public void FireIfDue(DateTimeOffset now)
            {
                if (_dueAt is not { } at || now < at) return;
                _dueAt = _interval == Timeout.InfiniteTimeSpan ? null : now + _interval;
                callback(state);
            }
            public void Dispose() => _dueAt = null;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    internal sealed class ProbeSettings : ISettingsStoreAccess
    {
        public string? Value { get; set; }
        public TaskCompletionSource? Gate;
        public volatile bool GateTaken;
        public Task WithSettingsStoreAsync(Func<IIntegrationSettingsStore, CancellationToken, Task> action, CancellationToken ct) => action(new Store(this), ct);
        public Task<T> WithSettingsStoreAsync<T>(Func<IIntegrationSettingsStore, CancellationToken, Task<T>> action, CancellationToken ct) => action(new Store(this), ct);

        private sealed class Store(ProbeSettings owner) : IIntegrationSettingsStore
        {
            public Task<IReadOnlyDictionary<string, string>> GetInstanceConfigAsync(Guid id, CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
            public Task SaveInstanceConfigAsync(Guid id, IReadOnlyDictionary<string, string> config, IEnumerable<string>? secrets, DateTimeOffset updatedAt, CancellationToken ct = default) => Task.CompletedTask;
            public Task DeleteInstanceConfigAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
            public Task SaveValueAsync<TValue>(string integrationKey, string settingKey, TValue value, DateTimeOffset updatedAt, CancellationToken ct)
            {
                owner.Value = value is JsonElement element ? element.GetString() : value?.ToString();
                return Task.CompletedTask;
            }
            public async Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey, CancellationToken ct)
            {
                var gate = Interlocked.Exchange(ref owner.Gate, null);
                if (gate is not null)
                {
                    owner.GateTaken = true;
                    await gate.Task;
                    ct.ThrowIfCancellationRequested();
                }
                return RecordingSettings.Stored<TValue>(owner.Value);
            }
        }
    }
}
