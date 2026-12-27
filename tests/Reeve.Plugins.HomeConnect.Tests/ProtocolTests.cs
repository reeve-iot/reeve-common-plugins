using System.Text;
using Reeve.Plugins.HomeConnect.Protocol;

namespace Reeve.Plugins.HomeConnect.Tests;

public sealed class ProtocolTests
{
    private static async Task<List<StreamEvent>> ReadAsync(string text, int chunk)
    {
        var received = new List<StreamEvent>();
        await using var stream = new Trickle(Encoding.UTF8.GetBytes(text), chunk);
        var read = async () =>
        {
            await foreach (var message in HomeConnectEventStream.ReadAsync(stream, TimeProvider.System, CancellationToken.None))
            {
                received.Add(message);
            }
        };
        await read.Should().ThrowAsync<HomeConnectException>().WithMessage("*ended the event stream*");
        return received;
    }

    [Theory]
    [InlineData("\n", 1)]
    [InlineData("\r\n", 3)]
    [InlineData("\r\n", 4096)]
    public async Task Events_are_read_whatever_their_line_ends_and_however_they_are_cut(string end, int chunk)
    {
        var text = string.Join(end,
            "event: KEEP-ALIVE", "data: ", "",
            "event:NOTIFY", """data: {"items":[{"key":"A.Option.B","value":"°C"},""", """data: {"key":"A.Option.C","value":2}]}""", "id: X-1", "",
            ": a comment", "event: CONNECTED", "data:", "id: X-2", "",
            "event: STATUS", """data: {"key":"A.Status.D","value":true}""", "id: X-1", "",
            "event: SOMETHING-NEW", "data: {}", "id: X-1", "", "");

        var events = await ReadAsync(text, chunk);

        events.Select(message => (message.Kind, message.ApplianceId, message.Items.Count)).Should().Equal(
            (StreamEventKind.Notify, "X-1", 2), (StreamEventKind.Connected, "X-2", 0), (StreamEventKind.Status, "X-1", 1));
        events[0].Items[0].GetProperty("value").GetString().Should().Be("°C");
    }

    [Fact]
    public async Task An_endless_event_is_refused()
    {
        await using var stream = new Trickle(Encoding.UTF8.GetBytes("data: " + new string('x', 1_100_000)), 65536);

        var read = async () =>
        {
            await foreach (var _ in HomeConnectEventStream.ReadAsync(stream, TimeProvider.System, CancellationToken.None))
            {
            }
        };

        await read.Should().ThrowAsync<HomeConnectException>().WithMessage("*too long*");
    }

    [Fact]
    public async Task Reads_stay_below_the_limits_of_a_minute_and_a_day()
    {
        var clock = new ManualClock();
        var budget = new RequestBudget(clock);
        var sent = new List<DateTimeOffset>();

        for (var read = 0; read < 900; read++)
        {
            var wait = budget.WaitForReadAsync(CancellationToken.None);
            while (!wait.IsCompleted)
            {
                clock.Advance(budget.PausedUntil - clock.GetUtcNow() is { Ticks: > 0 } pause ? pause : TimeSpan.FromSeconds(1));
            }

            await wait;
            sent.Add(clock.GetUtcNow());
        }

        MostWithin(TimeSpan.FromMinutes(1)).Should().BeLessThanOrEqualTo(40);
        MostWithin(TimeSpan.FromDays(1)).Should().BeLessThanOrEqualTo(800);

        int MostWithin(TimeSpan window) => sent.Max(start => sent.Count(at => at >= start && at < start + window));
    }

    [Fact]
    public async Task A_restart_continues_the_count_of_the_day_and_the_pause_Home_Connect_asked_for()
    {
        var clock = new ManualClock();
        var before = new RequestBudget(clock);
        for (var command = 0; command < 800; command++)
        {
            before.TakeCommand();
        }

        before.Block(TimeSpan.FromHours(25));
        var after = new RequestBudget(clock);

        after.Import(before.Export());

        after.TakeCommand().Should().BeCloseTo(TimeSpan.FromHours(25), TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromHours(23));
        var read = after.WaitForReadAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromHours(1.9));
        read.IsCompleted.Should().BeFalse();
        clock.Advance(TimeSpan.FromHours(0.2));
        await read;
    }

    [Fact]
    public void A_restart_does_not_shorten_the_pause_Home_Connect_asked_for()
    {
        var clock = new ManualClock();
        clock.Advance(TimeSpan.FromTicks((TimeSpan.TicksPerSecond * 9 / 10) - (clock.GetUtcNow().Ticks % TimeSpan.TicksPerSecond) + TimeSpan.TicksPerSecond));
        var before = new RequestBudget(clock);
        before.Block(TimeSpan.FromSeconds(25));
        var after = new RequestBudget(clock);
        after.Import(before.Export());

        clock.Advance(TimeSpan.FromSeconds(24.9));

        after.TakeCommand().Should().NotBeNull();
    }

    [Fact]
    public void A_replica_with_old_requests_takes_over_the_newer_count_of_another()
    {
        var clock = new ManualClock();
        var (earlier, other) = (new RequestBudget(clock), new RequestBudget(clock));
        Send(earlier, 900);
        clock.Advance(TimeSpan.FromHours(25));
        Send(other, 800);

        earlier.Import(other.Export());

        earlier.WaitForReadAsync(CancellationToken.None).IsCompleted.Should().BeFalse();

        static void Send(RequestBudget budget, int count)
            => Enumerable.Range(0, count).ToList().ForEach(_ => budget.TakeCommand());
    }

    [Fact]
    public async Task After_a_restart_the_requests_of_the_last_day_still_count_for_reads_and_not_for_commands()
    {
        var clock = new ManualClock();
        var before = new RequestBudget(clock);
        for (var command = 0; command < 800; command++)
        {
            before.TakeCommand();
        }

        var after = new RequestBudget(clock);
        after.Import(before.Export());

        after.TakeCommand().Should().BeNull();
        var read = after.WaitForReadAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromHours(23));
        read.IsCompleted.Should().BeFalse();
        clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        await read;
    }

    private sealed class Trickle(byte[] content, int chunk) : MemoryStream(content)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Read(buffer.Span[..Math.Min(chunk, buffer.Length)]));
    }
}
