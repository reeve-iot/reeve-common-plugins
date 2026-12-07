using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Plugins.Shared;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ConnectionLeaseRetryTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(30);

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException($"Timed out waiting for {what}.");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task A_schedule_during_the_in_flight_connect_gets_another_round_with_the_newest_target()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var targets = new System.Collections.Concurrent.ConcurrentQueue<int>();
        var retry = new ConnectionLeaseRetry<int>(async (_, target, _) =>
        {
            targets.Enqueue(target);
            if (targets.Count == 1)
            {
                entered.SetResult();
                await proceed.Task;
            }

            return true;
        }, NullLogger.Instance, "test") { Interval = Interval };
        using var cts = new CancellationTokenSource();

        retry.Schedule("d", 1, cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        retry.Schedule("d", 2, cts.Token);
        proceed.SetResult();

        await WaitUntilAsync(() => targets.Count >= 2, "the second round");
        targets.Should().Equal(1, 2);

        await cts.CancelAsync();
        await retry.StopAsync();
    }

    [Fact]
    public async Task A_connect_that_keeps_throwing_waits_the_interval_between_attempts()
    {
        var interval = TimeSpan.FromMilliseconds(200);
        var attempts = new System.Collections.Concurrent.ConcurrentQueue<long>();
        var retry = new ConnectionLeaseRetry<int>((_, _, _) =>
        {
            attempts.Enqueue(System.Diagnostics.Stopwatch.GetTimestamp());
            throw new InvalidOperationException("boom");
        }, NullLogger.Instance, "test") { Interval = interval };
        using var cts = new CancellationTokenSource();

        retry.Schedule("d", 1, cts.Token);
        await WaitUntilAsync(() => attempts.Count >= 3, "three attempts");
        await cts.CancelAsync();
        await retry.StopAsync();

        var stamps = attempts.ToArray();
        for (var i = 1; i < stamps.Length; i++)
            System.Diagnostics.Stopwatch.GetElapsedTime(stamps[i - 1], stamps[i]).Should().BeGreaterThanOrEqualTo(interval - TimeSpan.FromMilliseconds(15));
    }
}
