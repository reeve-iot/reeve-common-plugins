using AwesomeAssertions;
using Reeve.Plugins.AndroidTvRemote.Tests.Support;
using Xunit;

namespace Reeve.Plugins.AndroidTvRemote.Tests;

public sealed class ManualTimeProviderTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromMinutes(10);

    private readonly ManualTimeProvider clock = new();

    [Fact]
    public async Task A_timer_that_is_disarmed_before_the_waiter_continues_is_still_told()
    {
        var gate = new GatedContext();
        var armed = gate.Run(() => clock.WhenArmedWithinAsync(Wait, Wait));

        await clock.CreateTimer(_ => { }, null, Wait, Timeout.InfiniteTimeSpan).DisposeAsync();
        gate.Open();

        (await armed).Due.Should().Be(Wait);
    }

    [Fact]
    public async Task A_timer_that_is_gone_does_not_let_another_one_run_out()
    {
        var ranOut = false;
        var gone = clock.CreateTimer(_ => { }, null, Wait, Timeout.InfiniteTimeSpan);
        var armed = await clock.WhenArmedWithinAsync(Wait, Wait);
        await gone.DisposeAsync();
        await using var other = clock.CreateTimer(_ => ranOut = true, null, Wait / 2, Timeout.InfiniteTimeSpan);

        clock.RunOut(armed).Should().BeFalse();

        ranOut.Should().BeFalse();
        clock.GetUtcNow().Should().Be(DateTimeOffset.UnixEpoch);
    }

    [Fact]
    public async Task A_timer_that_is_still_armed_runs_out()
    {
        var ranOut = false;
        await using var timer = clock.CreateTimer(_ => ranOut = true, null, Wait, Timeout.InfiniteTimeSpan);

        clock.RunOut(await clock.WhenArmedWithinAsync(Wait, Wait)).Should().BeTrue();

        ranOut.Should().BeTrue();
    }

    private sealed class GatedContext : SynchronizationContext
    {
        private readonly TaskCompletionSource opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public T Run<T>(Func<T> start)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try { return start(); }
            finally { SetSynchronizationContext(previous); }
        }

        public void Open() => opened.TrySetResult();

        public override void Post(SendOrPostCallback d, object? state) =>
            opened.Task.ContinueWith(_ => d(state), TaskScheduler.Default);
    }
}
