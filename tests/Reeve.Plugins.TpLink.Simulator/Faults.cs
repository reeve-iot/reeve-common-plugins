namespace Reeve.Plugins.TpLink.Simulator;

public sealed class Faults
{
    private int damagedReplies;
    private int badSignatures;
    private int requestsUntilExpiry;

    public bool RefusesCommands { get; set; }

    public bool IgnoresCommands { get; set; }

    public bool RejectsEverySession { get; set; }

    public bool NeedsThirdPartyCompatibility { get; set; }

    public bool Hangs { get; set; }

    public void DamageReplies(int count) => Interlocked.Exchange(ref damagedReplies, count);

    public void SignRepliesWrongly(int count) => Interlocked.Exchange(ref badSignatures, count);

    public void ExpireSession(int atRequest = 1) => Interlocked.Exchange(ref requestsUntilExpiry, atRequest);

    internal bool TakeDamage() => Take(ref damagedReplies);

    internal bool TakeBadSignature() => Take(ref badSignatures);

    internal bool TakeExpiry() => Volatile.Read(ref requestsUntilExpiry) > 0 && Interlocked.Decrement(ref requestsUntilExpiry) == 0;

    private static bool Take(ref int counter)
    {
        if (Interlocked.Decrement(ref counter) >= 0)
        {
            return true;
        }

        Interlocked.Increment(ref counter);
        return false;
    }
}
