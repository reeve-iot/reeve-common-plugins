namespace Reeve.Plugins.TpLink.Simulator;

public sealed class Faults
{
    private int damagedReplies;
    private int badSignatures;
    private int expiredSessions;

    public bool RefusesCommands { get; set; }

    public bool IgnoresCommands { get; set; }

    public bool RejectsEverySession { get; set; }

    public bool NeedsThirdPartyCompatibility { get; set; }

    public bool Hangs { get; set; }

    public void DamageReplies(int count) => Interlocked.Exchange(ref damagedReplies, count);

    public void SignRepliesWrongly(int count) => Interlocked.Exchange(ref badSignatures, count);

    public void ExpireSession() => Interlocked.Exchange(ref expiredSessions, 1);

    internal bool TakeDamage() => Take(ref damagedReplies);

    internal bool TakeBadSignature() => Take(ref badSignatures);

    internal bool TakeExpiry() => Take(ref expiredSessions);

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
