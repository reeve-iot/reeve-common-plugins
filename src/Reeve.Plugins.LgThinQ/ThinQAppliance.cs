using System.Text.Json.Nodes;
using Reeve.Plugins.LgThinQ.Api;
using Reeve.Plugins.LgThinQ.Devices;

namespace Reeve.Plugins.LgThinQ;

internal sealed class ThinQAppliance(ThinQListedDevice listed, JsonObject profile, bool reportsEnergy)
{
    public const int SubscriptionHours = 24;

    private readonly string profileText = profile.ToJsonString();
    private readonly Lock timing = new();
    private JsonObject requested = [];
    private DateTimeOffset? dueAt = DateTimeOffset.MinValue;
    private DateTimeOffset? confirmAt;
    private bool pushConfirms;

    public ThinQListedDevice Listed { get; private set; } = listed;

    public IReadOnlyList<ThinQUnit> Units { get; private set; } = ThinQUnits.Build(listed, profile, reportsEnergy);

    public bool ReportsEnergy { get; } = reportsEnergy;

    public Dictionary<string, string> Announced { get; } = new(StringComparer.Ordinal);

    public JsonNode? State { get; private set; }

    public bool Offline { get; set; }

    public ThinQEnergy? Energy { get; set; }

    public DateTimeOffset NextEnergyRead { get; set; }

    public DateTimeOffset? ReadAt
    {
        get
        {
            lock (timing)
            {
                return confirmAt ?? dueAt;
            }
        }
    }

    public DateTimeOffset LastRead { get; set; } = DateTimeOffset.MinValue;

    public DateTimeOffset? RenewAt { get; set; }

    public int TimesMissing { get; set; }

    public JsonNode? StateAsRequested => State is { } state && requested.Count > 0 ? ThinQJson.Merge(state, requested) : State;

    public void ReadBefore(DateTimeOffset at)
    {
        lock (timing)
        {
            dueAt = dueAt is { } known && known < at ? known : at;
        }
    }

    public void ConfirmAt(DateTimeOffset at, bool byPushToo)
    {
        lock (timing)
        {
            pushConfirms = byPushToo && (confirmAt is null || pushConfirms);
            confirmAt = at;
        }
    }

    public void FinishReading()
    {
        lock (timing)
        {
            dueAt = null;
            confirmAt = null;
        }
    }

    public void TakeState(JsonNode state)
    {
        State = state;
        Offline = false;
        requested = [];
    }

    public void TakeReport(JsonNode report)
    {
        State = ThinQJson.Merge(State!, report);
        lock (timing)
        {
            if (confirmAt is null)
            {
                requested = [];
            }
            else if (pushConfirms && ReportsRequested(report) && ThinQJson.Covers(State, requested))
            {
                requested = [];
                confirmAt = null;
            }
        }
    }

    public void Remember(JsonObject settings) => requested = ThinQJson.Merge(requested, settings).AsObject();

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

    private bool ReportsRequested(JsonNode report) =>
        requested.Any(entry => entry.Value is { } wanted && ThinQJson.Covers((report as JsonObject)?[entry.Key], wanted));

    public string Signature(ThinQUnit unit, JsonNode state) => $"{unit.FriendlyName}\n{ReportsEnergy}\n{unit.Domain(state)}\n{profileText}";
}
