namespace Reeve.Plugins.HomeConnect.Protocol;

internal sealed record RequestLog(long SavedAt, long BlockedUntil, long[] Minutes, int[] Counts);

internal sealed class RequestBudget(TimeProvider clock)
{
    internal static readonly TimeSpan DefaultBlock = TimeSpan.FromSeconds(60);

    private const long SecondsPerMinute = 60;

    private const int FailuresBeforePause = 5;

    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LongestDefaultBlock = TimeSpan.FromHours(1);

    private static readonly (TimeSpan Window, int Reads)[] Limits =
    [
        (TimeSpan.FromSeconds(1), 8),
        (TimeSpan.FromMinutes(1), 40),
        (TimeSpan.FromDays(1), 800),
    ];

    private readonly Lock _gate = new();
    private readonly List<DateTimeOffset> _sent = [];
    private DateTimeOffset _blockedUntil;
    private DateTimeOffset _pausedUntil;
    private int _refusals;
    private int _failuresInARow;
    private DateTimeOffset _lastFailure;
    private int _unsaved;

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

    public int Unsaved
    {
        get
        {
            lock (_gate)
            {
                return _unsaved;
            }
        }
    }

    public async Task<DateTimeOffset> WaitForReadAsync(CancellationToken cancellationToken)
    {
        while (Take(FreeForRead) is { } wait)
        {
            await Task.Delay(wait, clock, cancellationToken).ConfigureAwait(false);
        }

        return clock.GetUtcNow();
    }

    public async Task WaitForStreamAsync(CancellationToken cancellationToken)
    {
        while (Take(now => now) is { } wait)
        {
            await Task.Delay(wait, clock, cancellationToken).ConfigureAwait(false);
        }
    }

    public TimeSpan? TakeCommand() => Take(now => now);

    public void Accepted()
    {
        lock (_gate)
        {
            _refusals = 0;
            _failuresInARow = 0;
        }
    }

    public void Failed()
    {
        lock (_gate)
        {
            _failuresInARow = FailuresAreOld ? 1 : _failuresInARow + 1;
            _lastFailure = clock.GetUtcNow();
        }
    }

    public DateTimeOffset? ReadsResumeAt(int requests)
    {
        lock (_gate)
        {
            return FailuresAreOld || _failuresInARow + requests <= FailuresBeforePause ? null : _lastFailure + FailureWindow;
        }
    }

    private bool FailuresAreOld => clock.GetUtcNow() - _lastFailure >= FailureWindow;

    public void Block(TimeSpan? retryAfter)
    {
        lock (_gate)
        {
            var fallback = TimeSpan.FromTicks(Math.Min(DefaultBlock.Ticks << Math.Min(_refusals, 6), LongestDefaultBlock.Ticks));
            _refusals++;
            _unsaved++;
            var until = clock.GetUtcNow() + (retryAfter is { } wait && wait > TimeSpan.Zero ? wait : fallback);
            _blockedUntil = until > _blockedUntil ? until : _blockedUntil;
        }
    }

    public void SaveFailed()
    {
        lock (_gate)
        {
            _unsaved++;
        }
    }

    public RequestLog Export()
    {
        lock (_gate)
        {
            Forget(clock.GetUtcNow());
            _unsaved = 0;
            var minutes = _sent.CountBy(sent => sent.ToUnixTimeSeconds() / SecondsPerMinute).OrderBy(minute => minute.Key).ToList();
            return new RequestLog(
                RoundedUp(clock.GetUtcNow()), RoundedUp(_blockedUntil),
                [.. minutes.Select(minute => minute.Key)], [.. minutes.Select(minute => minute.Value)]);
        }
    }

    private static long RoundedUp(DateTimeOffset time) => (time.UtcTicks - DateTimeOffset.UnixEpoch.Ticks + TimeSpan.TicksPerSecond - 1) / TimeSpan.TicksPerSecond;

    public void Import(RequestLog log)
    {
        lock (_gate)
        {
            Forget(clock.GetUtcNow());
            var saved = log.Minutes.Zip(log.Counts, (minute, count) => (
                At: DateTimeOffset.FromUnixTimeSeconds(Math.Min((minute + 1) * SecondsPerMinute, log.SavedAt)), Count: count));
            var restored = saved.SelectMany(entry => Enumerable.Repeat(entry.At, Math.Clamp(entry.Count, 0, 1000))).ToList();
            if (restored.Count >= _sent.Count)
            {
                _sent.Clear();
                _sent.AddRange(restored);
                _sent.Sort();
            }

            var blocked = DateTimeOffset.FromUnixTimeSeconds(log.BlockedUntil);
            _blockedUntil = blocked > _blockedUntil ? blocked : _blockedUntil;
        }
    }

    private TimeSpan? Take(Func<DateTimeOffset, DateTimeOffset> freeFrom)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            Forget(now);
            var free = freeFrom(now);
            free = _blockedUntil > free ? _blockedUntil : free;
            if (free > now)
            {
                _pausedUntil = free;
                return free - now;
            }

            _pausedUntil = default;
            _sent.Add(now);
            _unsaved++;
            return null;
        }
    }

    private DateTimeOffset FreeForRead(DateTimeOffset now)
    {
        var free = now;
        foreach (var (window, reads) in Limits)
        {
            if (_sent.Count >= reads && _sent[^reads] + window is var next && next > free)
            {
                free = next;
            }
        }

        return free;
    }

    private void Forget(DateTimeOffset now) => _sent.RemoveAll(sent => now - sent >= Limits[^1].Window);
}
