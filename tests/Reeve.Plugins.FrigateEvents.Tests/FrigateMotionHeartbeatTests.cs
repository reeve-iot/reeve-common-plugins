using AwesomeAssertions;
using Reeve.Plugins.FrigateEvents.Frigate;
using Xunit;

namespace Reeve.Plugins.FrigateEvents.Tests;

public class FrigateMotionHeartbeatTests
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task A_failing_first_beat_is_reported_and_the_repeat_goes_on()
    {
        var clock = new ManualTimeProvider();
        var failures = new List<Exception>();
        var calls = 0;
        using var heartbeat = new FrigateMotionHeartbeat(
            clock, Every, () => true, () => { }, () => ++calls == 1 ? throw new InvalidOperationException("first") : Task.CompletedTask,
            failures.Add);

        await heartbeat.StartAsync();
        clock.Advance(Every);

        failures.Should().ContainSingle().Which.Message.Should().Be("first");
        calls.Should().Be(2);
        heartbeat.IsRunning.Should().BeTrue();
    }

    [Fact]
    public async Task A_failing_repeated_beat_is_reported_without_stopping_the_heartbeat()
    {
        var clock = new ManualTimeProvider();
        var failures = new List<Exception>();
        var calls = 0;
        using var heartbeat = new FrigateMotionHeartbeat(
            clock, Every, () => true, () => { }, () => ++calls == 2 ? Task.FromException(new InvalidOperationException("second")) : Task.CompletedTask,
            failures.Add);

        await heartbeat.StartAsync();
        clock.Advance(Every);
        clock.Advance(Every);

        failures.Should().ContainSingle().Which.Message.Should().Be("second");
        calls.Should().Be(3);
    }
}
