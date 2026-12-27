namespace Reeve.Plugins.Onvif.Tests;

internal sealed class ManualClock(Signal changed) : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate) { return _now; }
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => GetUtcNow().UtcTicks;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, () => callback(state));
        lock (_gate) { _timers.Add(timer); }
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan amount)
    {
        List<ManualTimer> due;
        lock (_gate)
        {
            _now += amount;
            due = [.. _timers.Where(timer => timer.TakeIfDue(_now))];
        }

        due.ForEach(timer => timer.Fire());
    }

    public bool Waits(TimeSpan longest)
    {
        lock (_gate) { return _timers.Exists(timer => timer.Due is not null && timer.Wait > TimeSpan.Zero && timer.Wait <= longest); }
    }

    public bool WaitsExactly(TimeSpan wait)
    {
        lock (_gate) { return _timers.Exists(timer => timer.Due is not null && timer.Wait == wait); }
    }

    private sealed class ManualTimer(ManualClock clock, Action fire) : ITimer
    {
        public DateTimeOffset? Due { get; private set; }

        public TimeSpan Wait { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                Wait = dueTime;
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
            }

            clock.Changed();
            return true;
        }

        public bool TakeIfDue(DateTimeOffset now)
        {
            if (Due is not { } due || due > now)
            {
                return false;
            }

            Due = null;
            return true;
        }

        public void Fire() => fire();

        public void Dispose()
        {
            lock (clock._gate)
            {
                Due = null;
                clock._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private void Changed() => changed.Raise();
}
