using System.Collections.Concurrent;

namespace Reeve.Plugins.Onvif.Simulator;

internal sealed class Subscription(string id, DateTimeOffset expires)
{
    private readonly object _gate = new();
    private readonly Queue<string> _messages = new();
    private TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _ended;

    public string Id => id;

    public DateTimeOffset Expires { get; set; } = expires;

    public bool Ended
    {
        get { lock (_gate) { return _ended; } }
    }

    public void Add(string message)
    {
        lock (_gate)
        {
            _messages.Enqueue(message);
            _arrived.TrySetResult();
        }
    }

    public void End()
    {
        lock (_gate)
        {
            _ended = true;
            _arrived.TrySetResult();
        }
    }

    public async Task<IReadOnlyList<string>> TakeAsync(int most, TimeSpan patience, CancellationToken aborted)
    {
        Task arrived;
        lock (_gate)
        {
            arrived = _arrived.Task;
        }

        await Task.WhenAny(arrived, Task.Delay(patience, aborted));
        lock (_gate)
        {
            var taken = new List<string>();
            while (taken.Count < most && _messages.TryDequeue(out var message))
            {
                taken.Add(message);
            }

            if (_messages.Count == 0 && !_ended)
            {
                _arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            return taken;
        }
    }
}

internal sealed class Subscriptions
{
    private readonly ConcurrentDictionary<string, Subscription> _live = new();
    private int _count;

    public int Live => _live.Count;

    public int Created => Volatile.Read(ref _count);

    public Subscription Create(DateTimeOffset expires)
    {
        var subscription = new Subscription($"{Interlocked.Increment(ref _count)}", expires);
        _live[subscription.Id] = subscription;
        return subscription;
    }

    public Subscription? Find(string id, DateTimeOffset now)
    {
        if (_live.TryGetValue(id, out var found) && found.Expires <= now)
        {
            Remove(found);
            return null;
        }

        return found;
    }

    public void Remove(Subscription subscription)
    {
        _live.TryRemove(subscription.Id, out _);
        subscription.End();
    }

    public void Clear()
    {
        foreach (var subscription in _live.Values)
        {
            Remove(subscription);
        }
    }

    public void Publish(string message)
    {
        foreach (var subscription in _live.Values)
        {
            subscription.Add(message);
        }
    }
}
