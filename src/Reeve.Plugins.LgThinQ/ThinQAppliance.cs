using System.Text.Json.Nodes;
using Reeve.Plugins.LgThinQ.Api;
using Reeve.Plugins.LgThinQ.Devices;

namespace Reeve.Plugins.LgThinQ;

internal sealed class ThinQAppliance(ThinQListedDevice listed, JsonObject profile, bool reportsEnergy)
{
    public const int SubscriptionHours = 24;

    private readonly string profileText = profile.ToJsonString();
    private readonly JsonObject requested = [];

    public ThinQListedDevice Listed { get; private set; } = listed;

    public IReadOnlyList<ThinQUnit> Units { get; private set; } = ThinQUnits.Build(listed, profile, reportsEnergy);

    public bool ReportsEnergy { get; } = reportsEnergy;

    public Dictionary<string, string> Announced { get; } = new(StringComparer.Ordinal);

    public JsonNode? State { get; private set; }

    public bool Offline { get; set; }

    public ThinQEnergy? Energy { get; set; }

    public DateTimeOffset NextEnergyRead { get; set; }

    public DateTimeOffset? ReadAt { get; set; } = DateTimeOffset.MinValue;

    public DateTimeOffset LastRead { get; set; } = DateTimeOffset.MinValue;

    public DateTimeOffset? RenewAt { get; set; }

    public int TimesMissing { get; set; }

    public JsonNode? StateAsRequested => State is { } state && requested.Count > 0 ? ThinQJson.Merge(state, requested) : State;

    public void ReadBefore(DateTimeOffset at) => ReadAt = ReadAt is { } known && known < at ? known : at;

    public void TakeState(JsonNode state)
    {
        State = state;
        Offline = false;
        requested.Clear();
    }

    public void TakeReport(JsonNode report)
    {
        State = ThinQJson.Merge(State!, report);
        foreach (var name in (report as JsonObject)?.Select(entry => entry.Key) ?? [])
        {
            requested.Remove(name);
        }
    }

    public void Remember(JsonObject settings)
    {
        foreach (var (name, value) in settings)
        {
            requested[name] = value?.DeepClone();
        }
    }

    public void Inherit(ThinQAppliance known)
    {
        State = known.State;
        Offline = known.Offline;
        Energy = known.Energy;
        RenewAt = known.RenewAt;
    }

    public void Rename(ThinQListedDevice current)
    {
        if (current != Listed)
        {
            Listed = current;
            Units = ThinQUnits.Build(current, profile, ReportsEnergy);
        }
    }

    public string Signature(ThinQUnit unit, JsonNode state) => $"{unit.FriendlyName}\n{ReportsEnergy}\n{unit.Domain(state)}\n{profileText}";
}
