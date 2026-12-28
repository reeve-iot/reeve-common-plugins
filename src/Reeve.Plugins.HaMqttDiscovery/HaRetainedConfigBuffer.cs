using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.HaMqttDiscovery;

internal sealed class HaBufferedConfig(string type, string node, string obj, string payload, string? topic = null)
{
    public string Topic { get; } = topic ?? HaDiscoveryTopic.OfComponent(type, node, obj);

    public string Type { get; } = type;

    public string Node { get; } = node;

    public string Object { get; } = obj;

    public string Payload { get; } = payload;

    public bool Matches(HaBufferedConfig other) =>
        Type.Equals(other.Type, StringComparison.OrdinalIgnoreCase) && Node.Equals(other.Node, StringComparison.OrdinalIgnoreCase) &&
        Object.Equals(other.Object, StringComparison.OrdinalIgnoreCase) && Topic.Equals(other.Topic, StringComparison.OrdinalIgnoreCase);
}

internal sealed class HaRetainedConfigBuffer : IDisposable
{
    /// <summary>The most discovery configs buffered across all devices while retained bursts settle.</summary>
    public const int MaxConfigs = HaDeviceRegistry.MaxComponents;

    private static readonly TimeSpan FirstFlushRetryDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan LongestFlushRetryDelay = TimeSpan.FromSeconds(30);
    private const int RoundsPerDevice = 2;
    private static readonly TimeSpan ShortestTimerDelay = TimeSpan.FromMilliseconds(1);

    private readonly Guid _instanceId;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _settleQuiet;
    private readonly TimeSpan _settleMaximum;
    private readonly HaIngestState _ingest;
    private readonly Func<string, HaBufferedConfig[], CancellationToken, Task> _applyAsync;
    private readonly Func<string, CancellationToken, Task> _publishAsync;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _flushLock = new(1, 1);
    private readonly Dictionary<string, List<HaBufferedConfig>> _configs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The number of configs in <see cref="_configs"/>, kept under <see cref="_lock"/>. Every path that adds or
    /// removes an entry updates it; a device's list leaves the dictionary only once it is empty, or with all others
    /// in a clear.
    /// </summary>
    private int _count;
    private bool _overflowLogged;
    private readonly HashSet<string> _removalTombstones = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _unpublished = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _movingDevices = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Burst> _bursts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DevicePhase> _phases = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _flushRetryCts;
    private Task? _flushRetryLoop;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private CancellationTokenSource _tenureCts;
    private CancellationToken _tenureToken;
    private CancellationTokenSource? _settleCts;
    private readonly Dictionary<Task, CancellationTokenSource> _settleTasks = [];
    private long _settleGeneration;
    private DateTimeOffset _lastBuffered;

    public HaRetainedConfigBuffer(
        Guid instanceId,
        ILogger logger,
        TimeProvider timeProvider,
        HaMqttDiscoverySettings settings,
        HaIngestState ingest,
        Func<string, HaBufferedConfig[], CancellationToken, Task> applyAsync,
        Func<string, CancellationToken, Task> publishAsync)
    {
        _instanceId = instanceId;
        _logger = logger;
        _timeProvider = timeProvider;
        _settleQuiet = settings.RetainedSettleQuiet;
        _settleMaximum = settings.RetainedSettleMaximum;
        _ingest = ingest;
        _applyAsync = applyAsync;
        _publishAsync = publishAsync;
        _tenureCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _tenureToken = _tenureCts.Token;
    }

    private enum DevicePhase { Buffering, Flushing, Live }

    private sealed class Burst(DateTimeOffset deadline)
    {
        public DateTimeOffset Deadline { get; } = deadline;

        public bool Settled { get; set; }

        public bool Unflushed { get; set; }
    }

    private sealed class FlushPass
    {
        public bool FailureLogged { get; set; }

        public bool Progressed { get; set; }

        public List<string> Attempted { get; } = [];
    }

    public int Count
    {
        get
        {
            lock (_lock) return _count;
        }
    }

    public int ActuallyBuffered
    {
        get
        {
            lock (_lock) return _configs.Values.Sum(list => list.Count);
        }
    }

    public bool IsSettling(string deviceId)
    {
        lock (_lock) return _bursts.ContainsKey(deviceId);
    }

    public bool HasQueued(string deviceId)
    {
        lock (_lock) return _configs.TryGetValue(deviceId, out var queued) && queued.Count > 0;
    }

    public bool IsMoving(string deviceId)
    {
        lock (_lock) return _movingDevices.Contains(deviceId);
    }

    public void EndMove(string deviceId)
    {
        lock (_lock) _movingDevices.Remove(deviceId);
    }

    public void RenewTenure()
    {
        if (!_tenureCts.IsCancellationRequested) return;
        _tenureCts.Dispose();
        _tenureCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _tenureToken = _tenureCts.Token;
    }

    public Task EndTenureAsync() => _tenureCts.CancelAsync();

    public Task EndLifetimeAsync() => _lifetimeCts.CancelAsync();

    public void Dispose()
    {
        _tenureCts.Dispose();
        _lifetimeCts.Dispose();
    }

    public void Forget()
    {
        lock (_lock)
        {
            _configs.Clear();
            _count = 0;
            _overflowLogged = false;
            _removalTombstones.Clear();
            _unpublished.Clear();
            _movingDevices.Clear();
            _bursts.Clear();
            _phases.Clear();
            _settleCts = null;
        }
    }

    public async Task StopAsync()
    {
        Task settle;
        lock (_lock)
        {
            foreach (var cts in _settleTasks.Values) cts.Cancel();
            settle = Task.WhenAll(_settleTasks.Keys.ToArray());
        }
        await HaShutdown.AwaitAsync(settle, "retained settle", _logger, _instanceId);
        await StopFlushRetryAsync();
    }

    public void ForgetRemovedComponent(HaBufferedConfig removed, bool isMoving)
    {
        lock (_lock)
        {
            var queuedDeviceIds = _configs.Where(pair => pair.Value.Any(item => item.Matches(removed))).Select(pair => pair.Key).ToArray();
            foreach (var deviceId in queuedDeviceIds)
            {
                _removalTombstones.Add(ComponentKey(deviceId, removed));
                if (isMoving) _movingDevices.Add(deviceId);
                RemoveQueuedLocked(deviceId, removed);
            }
        }
    }

    public bool WasRemoved(string deviceId, HaBufferedConfig config)
    {
        lock (_lock) return _removalTombstones.Contains(ComponentKey(deviceId, config));
    }

    public bool Defer(string deviceId, HaBufferedConfig config, bool retained, bool fromRetainedFlush)
    {
        lock (_lock)
        {
            var componentKey = ComponentKey(deviceId, config);
            if (fromRetainedFlush && _removalTombstones.Contains(componentKey)) return true;
            _removalTombstones.Remove(componentKey);
            var phase = _phases.GetValueOrDefault(deviceId, DevicePhase.Live);
            if (fromRetainedFlush || (!retained && phase == DevicePhase.Live)) return false;
            BufferLocked(deviceId, config, phase);
            return true;
        }
    }

    private void BufferLocked(string deviceId, HaBufferedConfig config, DevicePhase phase)
    {
        if (!TryStoreLocked(deviceId, config)) return;
        if (!_bursts.TryGetValue(deviceId, out var burst))
            _bursts[deviceId] = burst = new Burst(_timeProvider.GetUtcNow() + _settleMaximum);
        _phases[deviceId] = phase == DevicePhase.Flushing ? DevicePhase.Flushing : DevicePhase.Buffering;
        burst.Unflushed = true;
        if (phase == DevicePhase.Flushing) return;
        _lastBuffered = _timeProvider.GetUtcNow();
        ScheduleSettleLocked();
    }

    public void HoldUntilChannelNumbersSaved(string deviceId, HaBufferedConfig config)
    {
        lock (_lock)
        {
            if (!TryStoreLocked(deviceId, config)) return;
            if (!_bursts.ContainsKey(deviceId))
                _bursts[deviceId] = new Burst(_timeProvider.GetUtcNow()) { Settled = true };
            if (_phases.GetValueOrDefault(deviceId, DevicePhase.Live) != DevicePhase.Flushing)
                _phases[deviceId] = DevicePhase.Buffering;
        }
        EnsureFlushRetryLoop();
    }

    public void HoldUntilPublished(string deviceId)
    {
        lock (_lock) _unpublished.Add(deviceId);
        EnsureFlushRetryLoop();
    }

    private bool TryStoreLocked(string deviceId, HaBufferedConfig config)
    {
        var existing = _configs.GetValueOrDefault(deviceId);
        var old = existing?.FindIndex(item => item.Matches(config)) ?? -1;
        if (old < 0 && !HasRoomLocked(config)) return false;
        if (existing is null)
            _configs[deviceId] = existing = [];
        if (old >= 0)
        {
            existing[old] = config;
            return true;
        }
        existing.Add(config);
        _count++;
        return true;
    }

    private void EnsureFlushRetryLoop()
    {
        lock (_lock)
        {
            if (_ingest.Stopped || _flushRetryLoop is { IsCompleted: false }) return;
            _flushRetryCts?.Dispose();
            _flushRetryCts = CancellationTokenSource.CreateLinkedTokenSource(_tenureToken);
            _flushRetryLoop = RetryFlushAsync(_flushRetryCts.Token);
        }
    }

    private async Task RetryFlushAsync(CancellationToken token)
    {
        await Task.Yield();
        var delay = FirstFlushRetryDelay;
        while (!token.IsCancellationRequested)
        {
            if (FlushRetryLoopDrained()) return;
            try { await Task.Delay(delay, _timeProvider, token); }
            catch (OperationCanceledException) { return; }
            var progressed = await FlushAsync(token);
            if (FlushRetryLoopDrained()) return;
            delay = progressed ? FirstFlushRetryDelay : Min(delay * 2, LongestFlushRetryDelay);
        }
    }

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left < right ? left : right;

    private static DateTimeOffset Max(DateTimeOffset left, DateTimeOffset right) => left > right ? left : right;

    private bool FlushRetryLoopDrained()
    {
        lock (_lock)
        {
            if (_unpublished.Count > 0 || _configs.Keys.Any(id => _bursts[id].Settled)) return false;
            _flushRetryLoop = null;
            return true;
        }
    }

    private async Task StopFlushRetryAsync()
    {
        CancellationTokenSource? cts;
        Task? flush;
        lock (_lock)
        {
            cts = _flushRetryCts;
            _flushRetryCts = null;
            flush = _flushRetryLoop;
        }
        if (cts is not null) await cts.CancelAsync();
        if (flush is not null) await HaShutdown.AwaitAsync(flush, "retained flush retry", _logger, _instanceId);
        cts?.Dispose();
    }

    private async Task SettleAsync(long generation, CancellationToken tenure, CancellationToken token)
    {
        try
        {
            while (true)
            {
                DateTimeOffset due;
                lock (_lock)
                {
                    if (_configs.Count == 0) return;
                    due = NextSettleDueLocked();
                }
                if (!await WaitUntilAsync(due, token)) return;
                bool current;
                lock (_lock) current = generation == _settleGeneration;
                if (!current || token.IsCancellationRequested) return;
                await FlushAsync(tenure, due);
                lock (_lock)
                    if (!_configs.Keys.Any(id => _bursts[id].Unflushed)) return;
            }
        }
        finally
        {
            lock (_lock)
            {
                if (generation == _settleGeneration) _settleCts = null;
            }
        }
    }

    private async Task<bool> WaitUntilAsync(DateTimeOffset due, CancellationToken token)
    {
        var delay = due - _timeProvider.GetUtcNow();
        if (delay < ShortestTimerDelay)
        {
            await Task.Yield();
            return true;
        }
        try
        {
            await Task.Delay(delay, _timeProvider, token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private DateTimeOffset NextSettleDueLocked()
    {
        var due = _lastBuffered + _settleQuiet;
        foreach (var id in _configs.Keys)
            if (_bursts[id] is { Unflushed: true } burst && burst.Deadline < due) due = burst.Deadline;
        return due;
    }

    private string[] TakeSettledDevicesLocked(DateTimeOffset now)
    {
        var quiet = now >= _lastBuffered + _settleQuiet;
        var settled = new List<string>();
        foreach (var id in _configs.Keys)
        {
            var burst = _bursts[id];
            if (!burst.Settled && (quiet || now >= burst.Deadline)) burst.Settled = true;
            if (!burst.Settled) continue;
            burst.Unflushed = false;
            settled.Add(id);
        }
        return settled.ToArray();
    }

    private void ScheduleSettleLocked()
    {
        _settleCts?.Cancel();
        var tenure = _tenureToken;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(tenure);
        _settleCts = cts;
        var task = SettleAsync(++_settleGeneration, tenure, cts.Token);
        RegisterSettleTask(task, cts);
    }

    public void RegisterSettleTask(Task task, CancellationTokenSource cts)
    {
        lock (_lock) _settleTasks.Add(task, cts);
        _ = task.ContinueWith(completed =>
        {
            lock (_lock) _settleTasks.Remove(completed);
            cts.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void RemoveQueuedLocked(string deviceId, HaBufferedConfig removed)
    {
        if (!_configs.TryGetValue(deviceId, out var queued)) return;
        ForgetLocked(queued.RemoveAll(item => item.Matches(removed)));
        if (queued.Count > 0) return;
        if (!_ingest.Registry.TryGetDiscoveredDevice(deviceId, out _))
        {
            _bursts[deviceId].Unflushed = true;
            return;
        }

        _configs.Remove(deviceId);
        if (_phases.GetValueOrDefault(deviceId, DevicePhase.Live) != DevicePhase.Buffering) return;
        _bursts.Remove(deviceId);
        _phases.Remove(deviceId);
    }

    private bool HasRoomLocked(HaBufferedConfig config)
    {
        if (_count < MaxConfigs) return true;
        if (!_overflowLogged)
        {
            _overflowLogged = true;
            _logger.LogWarning("[HaDiscovery:{Id}] Dropped discovery config {ComponentType}/{NodeId}/{ObjectId}: at most {Limit} configs are buffered while retained configs settle.",
                _instanceId, HaLogText.Safe(config.Type), HaLogText.Safe(config.Node), HaLogText.Safe(config.Object), MaxConfigs);
        }
        return false;
    }

    private void ForgetLocked(int removed)
    {
        _count -= removed;
        if (_count == 0) _overflowLogged = false;
    }

    private static string ComponentKey(string deviceId, HaBufferedConfig config) =>
        $"{deviceId}\u001f{config.Topic}\u001f{config.Type}\u001f{config.Node}\u001f{config.Object}";

    private async Task<bool> FlushAsync(CancellationToken cancellationToken, DateTimeOffset settledAsOf = default)
    {
        await _flushLock.WaitAsync(cancellationToken);
        try { return await FlushSettledDevicesAsync(settledAsOf, cancellationToken); }
        finally { _flushLock.Release(); }
    }

    private async Task<bool> FlushSettledDevicesAsync(DateTimeOffset settledAsOf, CancellationToken cancellationToken)
    {
        string[] deviceIds;
        lock (_lock)
        {
            deviceIds = TakeSettledDevicesLocked(Max(_timeProvider.GetUtcNow(), settledAsOf));
            foreach (var id in deviceIds) _phases[id] = DevicePhase.Flushing;
        }
        var pass = new FlushPass();
        foreach (var deviceId in deviceIds)
            await FlushDeviceAsync(deviceId, pass, cancellationToken);
        string[] unpublished;
        lock (_lock) unpublished = _unpublished.Except(pass.Attempted, StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var deviceId in unpublished)
            await PublishHeldAsync(deviceId, pass, cancellationToken);
        return pass.Progressed;
    }

    private async Task PublishAsync(string deviceId, CancellationToken cancellationToken)
    {
        lock (_lock) _unpublished.Remove(deviceId);
        try
        {
            await _publishAsync(deviceId, cancellationToken);
        }
        catch
        {
            HoldUntilPublished(deviceId);
            throw;
        }
    }

    private async Task PublishHeldAsync(string deviceId, FlushPass pass, CancellationToken cancellationToken)
    {
        try
        {
            await PublishAsync(deviceId, cancellationToken);
            pass.Progressed = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "[HaDiscovery:{Id}] Failed to publish device {DeviceId}; it is published again later.", _instanceId, HaLogText.Safe(deviceId));
        }
    }

    private async Task FlushDeviceAsync(string deviceId, FlushPass pass, CancellationToken cancellationToken)
    {
        var completed = false;
        try
        {
            completed = await DrainDeviceAsync(deviceId, pass, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            lock (_lock) _phases[deviceId] = DevicePhase.Buffering;
            if (cancellationToken.IsCancellationRequested) throw;
            EnsureFlushRetryLoop();
        }
        catch (Exception ex)
        {
            completed = KeepAfterFailure(deviceId, ex, pass);
        }
        finally
        {
            if (completed) FinishCompleted(deviceId, pass);
            else FinishIncomplete(deviceId);
        }
    }

    private async Task<bool> DrainDeviceAsync(string deviceId, FlushPass pass, CancellationToken cancellationToken)
    {
        for (var round = 1; round <= RoundsPerDevice; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HaBufferedConfig[] configs;
            lock (_lock)
            {
                if (!_configs.TryGetValue(deviceId, out var buffered)) break;
                configs = buffered.ToArray();
            }
            await _applyAsync(deviceId, configs, cancellationToken);
            if (round < RoundsPerDevice && HasConfigsBeyond(deviceId, configs)) continue;
            pass.Attempted.Add(deviceId);
            await PublishAsync(deviceId, cancellationToken);
            pass.Progressed = true;
            if (!RemoveFlushed(deviceId, configs)) return true;
        }
        lock (_lock) return !_configs.ContainsKey(deviceId);
    }

    private bool HasConfigsBeyond(string deviceId, HaBufferedConfig[] configs)
    {
        lock (_lock)
            return _configs.TryGetValue(deviceId, out var queued)
                && (queued.Any(item => !configs.Contains(item)) || EmptiedSince(queued, configs));
    }

    private static bool EmptiedSince(List<HaBufferedConfig> queued, HaBufferedConfig[] configs) => queued.Count == 0 && configs.Length > 0;

    private bool RemoveFlushed(string deviceId, HaBufferedConfig[] configs)
    {
        lock (_lock)
        {
            if (_configs.TryGetValue(deviceId, out var buffered) && !EmptiedSince(buffered, configs))
            {
                foreach (var item in configs)
                {
                    if (buffered.Remove(item)) ForgetLocked(1);
                }
                if (buffered.Count == 0) _configs.Remove(deviceId);
            }
            return _configs.ContainsKey(deviceId);
        }
    }

    private bool KeepAfterFailure(string deviceId, Exception ex, FlushPass pass)
    {
        if (!pass.FailureLogged)
        {
            _logger.LogError(ex, "[HaDiscovery:{Id}] Failed to flush retained discovery for device {DeviceId}; keeping it buffered.", _instanceId, deviceId);
            pass.FailureLogged = true;
        }
        bool completed;
        lock (_lock)
        {
            completed = !_configs.ContainsKey(deviceId);
            _phases[deviceId] = DevicePhase.Buffering;
        }
        if (!completed) EnsureFlushRetryLoop();
        return completed;
    }

    private void FinishCompleted(string deviceId, FlushPass pass)
    {
        lock (_lock)
        {
            if (!_configs.ContainsKey(deviceId))
            {
                _bursts.Remove(deviceId);
                _phases[deviceId] = DevicePhase.Live;
                pass.Progressed = true;
                return;
            }
            _phases[deviceId] = DevicePhase.Buffering;
            ScheduleSettleLocked();
        }
    }

    private void FinishIncomplete(string deviceId)
    {
        lock (_lock)
        {
            if (_configs.ContainsKey(deviceId))
            {
                _phases[deviceId] = DevicePhase.Buffering;
                return;
            }
            _bursts.Remove(deviceId);
            _phases[deviceId] = DevicePhase.Live;
        }
    }
}
