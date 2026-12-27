namespace Reeve.Plugins.Cast;

internal sealed class CastDeviceIdentity
{
    private readonly Lock gate = new();
    private string? key;
    private bool refused;

    public bool Known
    {
        get { lock (gate) return key is not null; }
    }

    public bool Accept(string? provenKey)
    {
        lock (gate)
        {
            refused = key is not null && key != provenKey;
            if (!refused) key = provenKey;
            return !refused;
        }
    }

    public void ReportedByDiscovery()
    {
        lock (gate)
        {
            if (!refused) return;
            key = null;
            refused = false;
        }
    }
}
