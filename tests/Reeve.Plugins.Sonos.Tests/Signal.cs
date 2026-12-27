namespace Reeve.Plugins.Sonos.Tests;

internal sealed class Signal
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    private readonly Lock gate = new();
    private readonly List<(Func<bool> Condition, TaskCompletionSource Reached)> waiting = [];

    public Task WhenAsync(Func<bool> condition)
    {
        lock (gate)
        {
            if (condition()) return Task.CompletedTask;
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((condition, reached));
            return reached.Task.WaitAsync(HangGuard);
        }
    }

    public void Raise()
    {
        lock (gate)
        {
            foreach (var entry in waiting.Where(entry => entry.Condition()).ToList())
            {
                waiting.Remove(entry);
                entry.Reached.TrySetResult();
            }
        }
    }
}
