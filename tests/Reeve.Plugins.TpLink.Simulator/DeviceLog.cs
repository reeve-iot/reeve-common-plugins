namespace Reeve.Plugins.TpLink.Simulator;

public sealed class DeviceLog
{
    private readonly Lock gate = new();
    private readonly List<string> entries = [];
    private int greetings;
    private int signIns;
    private int refusedSignIns;

    public Action<string>? Echo { get; set; }

    public int Greetings => Volatile.Read(ref greetings);

    public int SignIns => Volatile.Read(ref signIns);

    public int RefusedSignIns => Volatile.Read(ref refusedSignIns);

    public IReadOnlyList<string> Entries
    {
        get
        {
            lock (gate)
            {
                return [.. entries];
            }
        }
    }

    internal void Greeted() => Interlocked.Increment(ref greetings);

    internal void SignedIn() => Interlocked.Increment(ref signIns);

    internal void SignInRefused() => Interlocked.Increment(ref refusedSignIns);

    internal void Add(string entry)
    {
        lock (gate)
        {
            entries.Add(entry);
        }

        Echo?.Invoke(entry);
    }
}
