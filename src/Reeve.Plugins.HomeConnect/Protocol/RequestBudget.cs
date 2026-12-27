namespace Reeve.Plugins.HomeConnect.Protocol;

internal sealed class RequestBudget(TimeProvider clock)
{
    internal static readonly TimeSpan DefaultBlock = TimeSpan.FromSeconds(60);

    private static readonly (TimeSpan Window, int Reads)[] Limits =
    [
        (TimeSpan.FromSeconds(1), 8),
        (TimeSpan.FromMinutes(1), 40),
        (TimeSpan.FromDays(1), 800),
    ];

    private readonly object _gate = new();
    private readonly List<DateTimeOffset> _sent = [];
    private DateTimeOffset _blockedUntil;
    private DateTimeOffset _pausedUntil;

    public DateTimeOffset PausedUntil
    {
        get
        {
            lock (_gate)
            {
                return _pausedUntil;
            }
        }
    }

    public async Task WaitForReadAsync(CancellationToken cancellationToken)
    {
        while (TakeRead() is { } wait)
        {
            await Task.Delay(wait, clock, cancellationToken).ConfigureAwait(false);
        }
    }

    public TimeSpan? TakeCommand()
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            if (_blockedUntil > now)
            {
                return _blockedUntil - now;
            }

            _sent.Add(now);
            return null;
        }
    }

    public void Block(TimeSpan? retryAfter)
    {
        lock (_gate)
        {
            var until = clock.GetUtcNow() + (retryAfter is { } wait && wait > TimeSpan.Zero ? wait : DefaultBlock);
            _blockedUntil = until > _blockedUntil ? until : _blockedUntil;
        }
    }

    private TimeSpan? TakeRead()
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            _sent.RemoveAll(sent => now - sent >= Limits[^1].Window);
            var free = _blockedUntil > now ? _blockedUntil : now;
            foreach (var (window, reads) in Limits)
            {
                if (_sent.Count >= reads && _sent[^reads] + window is var next && next > free)
                {
                    free = next;
                }
            }

            if (free > now)
            {
                _pausedUntil = free;
                return free - now;
            }

            _pausedUntil = default;
            _sent.Add(now);
            return null;
        }
    }
}
