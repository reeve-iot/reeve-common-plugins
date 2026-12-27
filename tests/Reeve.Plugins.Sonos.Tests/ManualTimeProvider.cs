namespace Reeve.Plugins.Sonos.Tests;

internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object sync = new();
    private readonly List<ManualTimer> timers = [];
    private readonly List<(Func<bool> Armed, TaskCompletionSource Waiter)> armedWaiters = [];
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

    public Task WhenAnyTimerArmedAsync() => WhenArmedAsync(AnyArmedLocked);

    public Task WhenArmedAtAsync(DateTimeOffset at) => WhenArmedAsync(() => ArmedAtLocked(at));

    private Task WhenArmedAsync(Func<bool> armed)
    {
        lock (sync)
        {
            if (armed()) return Task.CompletedTask;
            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            armedWaiters.Add((armed, waiter));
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
        lock (sync) return ArmedAtLocked(at);
    }

    private bool ArmedAtLocked(DateTimeOffset at) => timers.Any(timer => timer.DueAt == at);

    private bool AnyArmedLocked() => timers.Any(timer => timer.DueAt is { } at && at > now);

    private void Arm(ManualTimer timer, TimeSpan dueTime, TimeSpan period)
    {
        TaskCompletionSource[] released = [];
        lock (sync)
        {
            timer.DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : now + dueTime;
            timer.Period = period;
            released = armedWaiters.Where(entry => entry.Armed()).Select(entry => entry.Waiter).ToArray();
            armedWaiters.RemoveAll(entry => released.Contains(entry.Waiter));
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
