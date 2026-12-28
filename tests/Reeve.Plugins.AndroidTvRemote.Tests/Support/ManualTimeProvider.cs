namespace Reeve.Plugins.AndroidTvRemote.Tests.Support;

internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object sync = new();
    private readonly List<ManualTimer> timers = [];
    private readonly List<(Func<ArmedTimer?> Find, TaskCompletionSource<ArmedTimer> Waiter)> armedWaiters = [];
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

    public Task<ArmedTimer> WhenArmedWithinAsync(TimeSpan least, TimeSpan most)
    {
        lock (sync)
        {
            if (ArmedWithinLocked(least, most) is { } armed) return Task.FromResult(armed);
            var waiter = new TaskCompletionSource<ArmedTimer>(TaskCreationOptions.RunContinuationsAsynchronously);
            armedWaiters.Add((() => ArmedWithinLocked(least, most), waiter));
            return waiter.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private ArmedTimer? ArmedWithinLocked(TimeSpan least, TimeSpan most) =>
        timers.Where(timer => timer.DueAt - now is { } due && due >= least && due <= most)
            .Select(timer => new ArmedTimer(timer, timer.DueAt!.Value, timer.DueAt.Value - now))
            .FirstOrDefault();

    public void Advance(TimeSpan amount)
    {
        ManualTimer[] due;
        lock (sync) due = AdvanceLocked(amount);
        foreach (var timer in due) timer.Fire();
    }

    public bool RunOut(ArmedTimer armed)
    {
        ManualTimer[] due;
        lock (sync)
        {
            if (((ManualTimer)armed.Timer).DueAt != armed.DueAt) return false;
            due = AdvanceLocked(armed.DueAt - now);
        }
        foreach (var timer in due) timer.Fire();
        return true;
    }

    private ManualTimer[] AdvanceLocked(TimeSpan amount)
    {
        now += amount;
        return timers.Where(timer => timer.TakeIfDueLocked(now)).ToArray();
    }

    private void Arm(ManualTimer timer, TimeSpan dueTime, TimeSpan period)
    {
        var released = new List<(TaskCompletionSource<ArmedTimer> Waiter, ArmedTimer Armed)>();
        lock (sync)
        {
            timer.DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : now + dueTime;
            timer.Period = period;
            foreach (var (find, waiter) in armedWaiters)
                if (find() is { } armed) released.Add((waiter, armed));
            armedWaiters.RemoveAll(entry => released.Exists(found => found.Waiter == entry.Waiter));
        }
        foreach (var (waiter, armed) in released) waiter.TrySetResult(armed);
    }

    private void Disarm(ManualTimer timer)
    {
        lock (sync) timer.DueAt = null;
    }

    internal sealed record ArmedTimer(ITimer Timer, DateTimeOffset DueAt, TimeSpan Due);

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
