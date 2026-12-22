namespace Reeve.Plugins.FrigateEvents.Tests;

internal sealed class ManualTimeProvider(DateTimeOffset? initial = null) : TimeProvider
{
    private DateTimeOffset _now = initial ?? DateTimeOffset.UnixEpoch;
    private readonly List<ManualTimer> _timers = [];
    public DateTimeOffset UtcNow { get => _now; set => _now = value; }
    public override DateTimeOffset GetUtcNow() => _now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _now.Ticks;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state, dueTime, period);
        _timers.Add(timer);
        return timer;
    }

    public void Advance(TimeSpan amount)
    {
        _now += amount;
        foreach (var timer in _timers.ToArray()) timer.FireDue(_now);
    }

    public void FireQueuedCallbacks()
    {
        foreach (var timer in _timers.ToArray()) timer.FireNow();
    }

    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state,
        TimeSpan due, TimeSpan period) : ITimer
    {
        private DateTimeOffset _due = owner._now + due;
        private TimeSpan _period = period;
        private bool _disposed;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (_disposed) return false;
            _period = period;
            _due = owner._now + dueTime;
            return true;
        }

        public void FireDue(DateTimeOffset now)
        {
            while (!_disposed && _due <= now)
            {
                callback(state);
                if (_period == Timeout.InfiniteTimeSpan) _due = DateTimeOffset.MaxValue;
                else if (_period <= TimeSpan.Zero) { _due = DateTimeOffset.MaxValue; return; }
                else _due += _period;
            }
        }

        public void FireNow() => callback(state);

        public void Dispose() => _disposed = true;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
