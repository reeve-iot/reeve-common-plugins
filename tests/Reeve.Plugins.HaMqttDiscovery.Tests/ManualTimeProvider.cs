namespace Reeve.Plugins.HaMqttDiscovery.Tests;

internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object sync = new();
    private readonly List<ManualTimer> timers = [];
    private readonly List<TaskCompletionSource> armedWaiters = [];
    private DateTimeOffset now = DateTimeOffset.UnixEpoch;

    public override DateTimeOffset GetUtcNow()
    {
        lock (sync) return now;
    }

    public override long GetTimestamp() => GetUtcNow().UtcTicks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (sync) timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    public Task WhenAnyTimerArmedAsync()
    {
        lock (sync)
        {
            if (AnyArmedLocked()) return Task.CompletedTask;
            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            armedWaiters.Add(waiter);
            return waiter.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    public void Advance(TimeSpan amount)
    {
        ManualTimer[] due;
        lock (sync)
        {
            now += amount;
            due = timers.Where(timer => timer.TakeIfDueLocked(now)).ToArray();
        }
        foreach (var timer in due) timer.Fire();
    }

    public bool IsArmedAt(DateTimeOffset at)
    {
        lock (sync) return timers.Any(timer => timer.DueAt == at);
    }

    public DateTimeOffset? NextDueAt
    {
        get
        {
            lock (sync) return timers.Select(timer => timer.DueAt).Where(at => at > now).Min();
        }
    }

    private bool AnyArmedLocked() => timers.Any(timer => timer.DueAt is { } at && at > now);

    private void Arm(ManualTimer timer, TimeSpan dueTime, TimeSpan period)
    {
        TaskCompletionSource[] released = [];
        lock (sync)
        {
            timer.DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : now + dueTime;
            timer.Period = period;
            if (AnyArmedLocked())
            {
                released = armedWaiters.ToArray();
                armedWaiters.Clear();
            }
        }
        foreach (var waiter in released) waiter.TrySetResult();
    }

    private void Disarm(ManualTimer timer)
    {
        lock (sync) timer.DueAt = null;
    }

    private sealed class ManualTimer(ManualTimeProvider clock, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? DueAt { get; set; }

        public TimeSpan Period { get; set; } = Timeout.InfiniteTimeSpan;

        public bool TakeIfDueLocked(DateTimeOffset at)
        {
            if (DueAt is not { } due || at < due) return false;
            DueAt = Period == Timeout.InfiniteTimeSpan ? null : at + Period;
            return true;
        }

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            clock.Arm(this, dueTime, period);
            return true;
        }

        public void Dispose() => clock.Disarm(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
