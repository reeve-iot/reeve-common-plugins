namespace Reeve.Plugins.LgThinQ;

internal sealed class ThinQSchedule(TimeSpan refreshInterval)
{
    public static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan LongestRetry = TimeSpan.FromHours(1);

    private static readonly TimeSpan ShortestReread = TimeSpan.FromMinutes(15);

    private readonly Lock gate = new();
    private readonly ThinQBackoff backoff = new(FirstRetry, LongestRetry);
    private DateTimeOffset nextRefresh = DateTimeOffset.MinValue;
    private DateTimeOffset nextReread = DateTimeOffset.MinValue;
    private DateTimeOffset pausedUntil = DateTimeOffset.MinValue;
    private bool rereadRequested;
    private bool accountBlocked;

    public int Failures
    {
        get
        {
            lock (gate)
            {
                return backoff.Failures;
            }
        }
    }

    public bool IsPaused(DateTimeOffset now)
    {
        lock (gate)
        {
            return now < pausedUntil;
        }
    }

    public bool IsAccountBlocked(DateTimeOffset now)
    {
        lock (gate)
        {
            return accountBlocked && now < pausedUntil;
        }
    }

    public bool IsRefreshDue(DateTimeOffset now)
    {
        lock (gate)
        {
            return now >= nextRefresh;
        }
    }

    public void Refreshed(DateTimeOffset now, bool complete)
    {
        lock (gate)
        {
            nextRefresh = now + (complete ? refreshInterval : ShortestReread);
            nextReread = now + ShortestReread;
            rereadRequested = false;
        }
    }

    public void RequestReread()
    {
        lock (gate)
        {
            rereadRequested = true;
        }
    }

    public bool TakeReread(DateTimeOffset now)
    {
        lock (gate)
        {
            if (!rereadRequested || now < nextReread)
            {
                return false;
            }

            rereadRequested = false;
            nextReread = now + ShortestReread;
            return true;
        }
    }

    public bool TrySucceed(DateTimeOffset now)
    {
        lock (gate)
        {
            if (now < pausedUntil)
            {
                return false;
            }

            backoff.Reset();
            accountBlocked = false;
            return true;
        }
    }

    public TimeSpan Failed(DateTimeOffset now, bool wholeAccount)
    {
        lock (gate)
        {
            var delay = backoff.Next();
            accountBlocked = wholeAccount;
            if (wholeAccount)
            {
                delay = LongestRetry;
                nextRefresh = DateTimeOffset.MinValue;
            }

            pausedUntil = now + delay;
            return delay;
        }
    }
}
