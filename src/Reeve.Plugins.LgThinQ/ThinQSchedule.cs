using Reeve.Plugins.LgThinQ.Api;

namespace Reeve.Plugins.LgThinQ;

internal sealed class ThinQSchedule(TimeSpan refreshInterval)
{
    public static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan LongestRetry = TimeSpan.FromHours(1);
    private static readonly TimeSpan RenewalInterval = TimeSpan.FromHours(ThinQApi.EventSubscriptionHours / 2.0);

    private DateTimeOffset nextRefresh = DateTimeOffset.MinValue;
    private DateTimeOffset nextRenewal = DateTimeOffset.MaxValue;
    private DateTimeOffset pausedUntil = DateTimeOffset.MinValue;

    public int Failures { get; private set; }

    public bool IsPaused(DateTimeOffset now) => now < pausedUntil;

    public bool IsRefreshDue(DateTimeOffset now) => now >= nextRefresh;

    public void Refreshed(DateTimeOffset now)
    {
        nextRefresh = now + refreshInterval;
        if (nextRenewal == DateTimeOffset.MaxValue)
        {
            nextRenewal = now + RenewalInterval;
        }
    }

    public bool TakeRenewal(DateTimeOffset now)
    {
        if (now < nextRenewal)
        {
            return false;
        }

        nextRenewal = now + RenewalInterval;
        return true;
    }

    public void Succeeded() => Failures = 0;

    public TimeSpan Failed(DateTimeOffset now, bool wholeAccount)
    {
        Failures++;
        var delay = wholeAccount ? LongestRetry : FirstRetry * Math.Pow(2, Math.Min(Failures - 1, 6));
        delay = delay > LongestRetry ? LongestRetry : delay;
        pausedUntil = now + delay;
        return delay;
    }
}
