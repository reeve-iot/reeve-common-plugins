using AwesomeAssertions;
using Reeve.Plugins.MideaAc.Protocol;

namespace Reeve.Plugins.MideaAc.Tests.Protocol;

public class MideaBackoffTests
{
    private static readonly TimeSpan Initial = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Maximum = TimeSpan.FromMinutes(2);

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 8)]
    [InlineData(6, 64)]
    public void The_delay_never_exceeds_the_exponential_ceiling_for_its_attempt(int attempt, int ceilingSeconds)
    {
        for (var i = 0; i < 200; i++)
        {
            var delay = MideaBackoff.NextDelay(attempt, Initial, Maximum);

            delay.Should().BePositive("a zero delay is a hot retry loop");
            delay.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(ceilingSeconds));
        }
    }

    [Fact]
    public void The_delay_is_capped_however_many_attempts_have_failed()
    {
        foreach (var attempt in new[] { 20, 100, 10_000, int.MaxValue })
        {
            for (var i = 0; i < 50; i++)
            {
                MideaBackoff.NextDelay(attempt, Initial, Maximum).Should().BeLessThanOrEqualTo(Maximum);
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void A_non_positive_attempt_is_treated_as_the_first_one(int attempt)
    {
        var delay = MideaBackoff.NextDelay(attempt, Initial, Maximum);

        delay.Should().BePositive();
        delay.Should().BeLessThanOrEqualTo(Initial);
    }

    [Fact]
    public void Repeated_calls_for_the_same_attempt_produce_a_spread_of_delays()
    {
        var distinct = Enumerable.Range(0, 100)
            .Select(_ => MideaBackoff.NextDelay(8, Initial, Maximum))
            .Distinct()
            .Count();

        distinct.Should().BeGreaterThan(50, "the delay is drawn fresh each time, not merely perturbed");
    }

    [Fact]
    public void A_maximum_below_the_initial_delay_is_rejected_rather_than_silently_inverted()
    {
        var act = () => MideaBackoff.NextDelay(1, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1));

        act.Should().Throw<ArgumentException>();
    }
}
