using Reeve.Plugins.LgThinQ.Api;

namespace Reeve.Plugins.LgThinQ;

internal sealed class ThinQTroubles
{
    private static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan LongestRetry = TimeSpan.FromHours(1);

    private readonly Dictionary<(string Id, string What), Trouble> known = [];

    public DateTimeOffset Failed(ThinQListedDevice device, string what, string reason, DateTimeOffset now)
    {
        var backoff = known.GetValueOrDefault((device.Id, what))?.Backoff ?? new ThinQBackoff(FirstRetry, LongestRetry);
        var retryAt = now + backoff.Next();
        known[(device.Id, what)] = new Trouble(device, reason, backoff, retryAt);
        return retryAt;
    }

    public void Succeeded(string id, string what) => known.Remove((id, what));

    public bool Has(string id, string what) => known.ContainsKey((id, what));

    public bool IsWaiting(string id, string what, DateTimeOffset now) =>
        known.TryGetValue((id, what), out var trouble) && now < trouble.RetryAt;

    public IReadOnlyList<ThinQListedDevice> Due(DateTimeOffset now, params string[] what) =>
        [.. known.Where(entry => what.Contains(entry.Key.What) && now >= entry.Value.RetryAt).Select(entry => entry.Value.Device).DistinctBy(device => device.Id)];

    public void KeepOnly(HashSet<string> present)
    {
        foreach (var gone in known.Keys.Where(key => !present.Contains(key.Id)).ToList())
        {
            known.Remove(gone);
        }
    }

    public string? Describe()
    {
        var parts = known.OrderBy(entry => entry.Value.Device.Name, StringComparer.Ordinal).ThenBy(entry => entry.Key.What, StringComparer.Ordinal)
            .Select(entry => $"{entry.Value.Device.Name}: {entry.Key.What} failed. {entry.Value.Reason}").ToList();
        return parts.Count == 0 ? null : $"{string.Join(" ", parts)} The other appliances are not affected.";
    }

    private sealed record Trouble(ThinQListedDevice Device, string Reason, ThinQBackoff Backoff, DateTimeOffset RetryAt);
}
