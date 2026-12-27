namespace Reeve.Plugins.Broadlink.Tests;

internal sealed class SkippingTime(TimeSpan skipFrom) : TimeProvider
{
    private long skippedTicks;

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref skippedTicks));

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime < skipFrom)
        {
            return base.CreateTimer(callback, state, dueTime, period);
        }

        Interlocked.Add(ref skippedTicks, dueTime.Ticks);
        return base.CreateTimer(callback, state, TimeSpan.Zero, period);
    }
}

internal sealed class ParkingTime(TimeSpan parkFrom) : TimeProvider
{
    private readonly TaskCompletionSource parked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Parked => parked.Task;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime < parkFrom)
        {
            return base.CreateTimer(callback, state, dueTime, period);
        }

        parked.TrySetResult();
        return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
    }
}
