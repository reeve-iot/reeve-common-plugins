using System.Security.Cryptography;

namespace Reeve.Plugins.MideaAc.Protocol;

internal static class MideaBackoff
{
    public static readonly TimeSpan DefaultInitial = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan DefaultMaximum = TimeSpan.FromMinutes(2);

    public static TimeSpan NextDelay(int attempt, TimeSpan? initial = null, TimeSpan? maximum = null)
    {
        var min = initial ?? DefaultInitial;
        var max = maximum ?? DefaultMaximum;

        if (max < min)
        {
            throw new ArgumentException($"Maximum backoff ({max}) is below the initial delay ({min}).", nameof(maximum));
        }

        var exponent = Math.Min(Math.Max(attempt, 1) - 1, 30);
        var ceilingTicks = min.Ticks * (1L << exponent);

        if (ceilingTicks <= 0 || ceilingTicks > max.Ticks)
        {
            ceilingTicks = max.Ticks;
        }

        var milliseconds = (int)Math.Min(ceilingTicks / TimeSpan.TicksPerMillisecond, int.MaxValue);
        return TimeSpan.FromMilliseconds(RandomNumberGenerator.GetInt32(1, Math.Max(2, milliseconds + 1)));
    }
}
