namespace Reeve.Plugins.DenonAvr;

internal sealed class DenonAvrSentValues(TimeProvider clock)
{
    private const int Kept = 64;

    private sealed record Entry(object Sender, DenonAvrExpectation Value, long At)
    {
        public bool Seen { get; set; }
    }

    private readonly Lock gate = new();
    private readonly List<Entry> entries = [];

    public void Note(object sender, IEnumerable<DenonAvrExpectation> values)
    {
        lock (gate)
        {
            entries.RemoveAll(e => e.Sender == sender);
            entries.AddRange(values.Select(v => new Entry(sender, v, clock.GetTimestamp())));
            if (entries.Count > Kept) entries.RemoveRange(0, entries.Count - Kept);
        }
    }

    public void TakeBack(object sender)
    {
        lock (gate) entries.RemoveAll(e => e.Sender == sender);
    }

    public void NoteSeen(object sender, string name)
    {
        lock (gate)
            foreach (var entry in entries.Where(e => e.Sender == sender && e.Value.Name == name)) entry.Seen = true;
    }

    public bool IsSeen(DenonAvrExpectation value)
    {
        lock (gate) return entries.Exists(e => ReferenceEquals(e.Value, value) && e.Seen);
    }

    public DenonAvrExpectation? Latest(string name, TimeSpan window, object sender) =>
        Others(name, window, sender).LastOrDefault();

    public IReadOnlyList<DenonAvrExpectation> Others(string name, TimeSpan window, object sender)
    {
        lock (gate)
            return entries.Where(e => e.Sender != sender && e.Value.Name == name && clock.GetElapsedTime(e.At) < window)
                .Select(e => e.Value).ToList();
    }
}

internal sealed class DenonAvrValueProof(
    DenonAvrExpectation value, int claim, DenonAvrExpectation? replaced, TimeSpan settleTime, TimeProvider clock)
{
    private bool replacedSeen;
    private long? shownSince;

    public DenonAvrExpectation Value => value;

    public int Claim => claim;

    public bool MayBeOld => replaced is not null && !replacedSeen;

    public bool Settling => shownSince is not null;

    public bool Seen { get; private set; }

    public bool IsGivenBy(DenonAvrZoneReading reading)
    {
        if (value.Reported(reading) is null) return true;
        if (!value.IsMet(reading))
        {
            replacedSeen |= replaced?.IsMet(reading) is true;
            shownSince = null;
            return false;
        }

        if (!MayBeOld) return Seen = true;
        shownSince ??= clock.GetTimestamp();
        return clock.GetElapsedTime(shownSince.Value) >= settleTime;
    }
}

internal sealed class DenonAvrSending
{
    public bool Begun { get; set; }

    public bool Arrived { get; set; }

    public IReadOnlyList<DenonAvrValueProof> Values { get; set; } = [];

    public int SoundModeClaim { get; set; }

    public DenonAvrSoundModeProof? SoundMode { get; set; }
}
