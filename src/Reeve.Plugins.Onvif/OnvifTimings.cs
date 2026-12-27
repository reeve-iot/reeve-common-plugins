using Reeve.Contracts;

namespace Reeve.Plugins.Onvif;

internal sealed record OnvifTimings
{
    public TimeSpan Describe { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan Retry { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan QuickRetry { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan DoubtfulSignIn { get; init; } = TimeSpan.FromMinutes(1);

    public TimeSpan RefusedSignIn { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan Request { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan Pull { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan FirstPull { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan PullSpacing { get; init; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan Confirm { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan Question { get; init; } = TimeSpan.FromSeconds(3);

    public TimeSpan Answer { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan LongestUnconfirmed { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan RingMemory { get; init; } = TimeSpan.FromMinutes(1);

    public TimeSpan OldestEvent { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan Follow { get; init; } = TimeSpan.FromMilliseconds(500);

    public int FollowLimit { get; init; } = 60;

    public TimeSpan Beat { get; init; } = CameraMotionReporting.RepeatEvery;

    public TimeSpan LeaseProbe { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan LeaseRetry { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan Farewell { get; init; } = TimeSpan.FromSeconds(3);

    public TimeSpan Media { get; init; } = TimeSpan.FromSeconds(60);
}
