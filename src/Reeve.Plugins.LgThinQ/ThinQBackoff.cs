namespace Reeve.Plugins.LgThinQ;

internal sealed class ThinQBackoff(TimeSpan first, TimeSpan longest)
{
    public static readonly TimeSpan Lasting = TimeSpan.FromHours(1);

    private const int MostDoublings = 10;

    public int Failures { get; private set; }

    public TimeSpan Next()
    {
        var delay = first * Math.Pow(2, Math.Min(Failures, MostDoublings));
        Failures++;
        return delay > longest ? longest : delay;
    }

    public void Reset() => Failures = 0;
}
