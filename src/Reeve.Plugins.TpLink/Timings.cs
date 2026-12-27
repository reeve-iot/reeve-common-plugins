namespace Reeve.Plugins.TpLink;

internal sealed record Timings
{
    public TimeSpan Request { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan? Poll { get; init; }
    public TimeSpan FollowerRetry { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan FirstRetry { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan LongestRetry { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan UnusableRetry { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan ConfirmPause { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan ScanRepeat { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan ScanQuiet { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan ShortestScanGap { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan Stop { get; init; } = TimeSpan.FromSeconds(10);
}
