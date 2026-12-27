using System.Net;
using Reeve.Plugins.TpLink.Discovery;

namespace Reeve.Plugins.TpLink;

internal sealed class KlapClaim(TimeProvider clock, TimeSpan pause)
{
    internal const int SilentSearchesToEnd = 3;

    private readonly Lock gate = new();
    private readonly Dictionary<IPAddress, Attempt> attempts = [];
    private IReadOnlyList<FoundDevice> candidates = [];
    private bool hasTooMany;
    private int silentSearches;
    private volatile bool stands;

    public bool Stands => stands;

    public bool HoldsAnswersBack
    {
        get
        {
            lock (gate)
            {
                return FreeAddresses() == 0 && candidates.Any(IsUntried);
            }
        }
    }

    public bool Renew(FoundAnswers answers)
    {
        lock (gate)
        {
            var hadTooMany = hasTooMany;
            hasTooMany = answers.HasTooManyKlaps;
            candidates = hasTooMany ? [] : answers.Klaps;
            silentSearches = 0;
            var isNew = !stands;
            stands = true;
            return isNew || hadTooMany != hasTooMany || candidates.Any(IsNew);
        }
    }

    public bool EndsAfterSilentSearch()
    {
        lock (gate)
        {
            if (!stands || ++silentSearches < SilentSearchesToEnd)
            {
                return false;
            }

            stands = false;
            candidates = [];
            hasTooMany = false;
            return true;
        }
    }

    public (IReadOnlyList<FoundDevice> Due, string? Refusal) Next(FoundDevice? known)
    {
        lock (gate)
        {
            var all = known is null || candidates.Any(candidate => candidate.EndPoint.Equals(known.EndPoint)) ? candidates : [known, .. candidates];
            var admitted = all.Where(IsUntried).Select(candidate => candidate.EndPoint.Address).Distinct().Take(FreeAddresses()).ToHashSet();
            var due = all.Where(candidate => attempts.TryGetValue(candidate.EndPoint.Address, out var last)
                ? !last.IsPaused || IsOver(last)
                : admitted.Contains(candidate.EndPoint.Address)).ToList();
            if (due.Count > 0)
            {
                return (due, null);
            }

            return (due, hasTooMany
                ? $"More than {FoundAnswers.MaxKlaps} different answers with the KLAP login carry the MAC address of this device."
                : attempts.Values.OrderByDescending(attempt => attempt.At).Select(attempt => attempt.Reason).FirstOrDefault()
                    ?? "The device does not answer with the KLAP login any more.");
        }
    }

    public void Failed(FoundDevice device, string reason, bool isRefused)
    {
        lock (gate)
        {
            foreach (var over in attempts.Where(entry => IsOver(entry.Value)).Select(entry => entry.Key).ToList())
            {
                attempts.Remove(over);
            }

            attempts[device.EndPoint.Address] = new Attempt(clock.GetUtcNow(), reason, isRefused);
        }
    }

    private bool IsNew(FoundDevice device) => IsUntried(device) && FreeAddresses() > 0;

    private bool IsUntried(FoundDevice device) => !attempts.ContainsKey(device.EndPoint.Address);

    private int FreeAddresses() => Math.Max(0, FoundAnswers.MaxKlaps - attempts.Values.Count(attempt => !IsOver(attempt)));

    private bool IsOver(Attempt attempt) => clock.GetUtcNow() - attempt.At >= pause;

    private sealed record Attempt(DateTimeOffset At, string Reason, bool IsPaused);
}
