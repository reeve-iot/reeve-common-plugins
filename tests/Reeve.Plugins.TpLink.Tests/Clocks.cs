namespace Reeve.Plugins.TpLink.Tests;

internal sealed class ParkingTime(TimeSpan shortest, TimeSpan longest) : TimeProvider
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);
    private readonly TaskCompletionSource parked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ParkingTime(TimeSpan exactly)
        : this(exactly, exactly)
    {
    }

    public Task WhenParkedAsync() => parked.Task.WaitAsync(Patience);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime < shortest || dueTime > longest)
        {
            return base.CreateTimer(callback, state, dueTime, period);
        }

        parked.TrySetResult();
        return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
    }
}

internal sealed class ShiftedTime(TimeSpan shift) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + shift;
}
