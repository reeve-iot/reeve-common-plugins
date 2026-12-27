namespace Reeve.Plugins.UniFiProtect.Tests;

internal sealed class ManualClock : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => GetUtcNow().UtcTicks;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, () => callback(state));
        timer.Change(dueTime, period);
        lock (_gate)
        {
            _timers.Add(timer);
        }

        return timer;
    }

    public void Advance(TimeSpan amount)
    {
        List<ManualTimer> due;
        lock (_gate)
        {
            _now += amount;
            due = _timers.Where(timer => timer.TakeIfDue(_now)).ToList();
        }

        due.ForEach(timer => timer.Fire());
    }

    public async Task AdvancePastPauseAsync(TimeSpan shortest)
    {
        var pause = await Awaiting.Eventually(() => Armed(shortest), "the plugin to pause before it tries again");
        Advance(pause.Wait);
    }

    private ManualTimer? Armed(TimeSpan shortest)
    {
        lock (_gate)
        {
            return _timers.Find(timer => timer.IsArmed && timer.Wait > shortest && timer.Wait < shortest * 1.5);
        }
    }

    private sealed class ManualTimer(ManualClock clock, Action fire) : ITimer
    {
        private DateTimeOffset? _due;
        private TimeSpan _period;

        public TimeSpan Wait { get; private set; }

        public bool IsArmed => _due is not null;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                (Wait, _period) = (dueTime, period);
                _due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
                return true;
            }
        }

        public bool TakeIfDue(DateTimeOffset now)
        {
            if (_due is not { } due || due > now)
            {
                return false;
            }

            _due = _period > TimeSpan.Zero ? now + _period : null;
            return true;
        }

        public void Fire() => fire();

        public void Dispose()
        {
            lock (clock._gate)
            {
                _due = null;
                clock._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
