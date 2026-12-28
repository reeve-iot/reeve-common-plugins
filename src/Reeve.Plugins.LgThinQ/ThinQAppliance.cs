using System.Text.Json.Nodes;
using Reeve.Plugins.LgThinQ.Api;
using Reeve.Plugins.LgThinQ.Devices;

namespace Reeve.Plugins.LgThinQ;

internal sealed class ThinQAppliance(ThinQListedDevice device, JsonObject deviceProfile, bool offersEnergy)
{
    public const int SubscriptionHours = 24;

    private JsonObject profile = deviceProfile;
    private string profileText = deviceProfile.ToJsonString();
    private readonly Lock timing = new();
    private JsonObject requested = [];
    private DateTimeOffset? dueAt = DateTimeOffset.MinValue;
    private DateTimeOffset? dueAfterReading;
    private DateTimeOffset? confirmAt;
    private bool pushConfirms;
    private bool isCommanded;
    private bool isReading;
    private bool commandedWhileReading;
    private bool reportedWhileCommanded;
    private JsonNode? reportedWhileReading;

    public ThinQListedDevice Listed { get; private set; } = device;

    public IReadOnlyList<ThinQUnit> Units { get; private set; } = ThinQUnits.Build(device, deviceProfile, offersEnergy);

    public bool ReportsEnergy { get; private set; } = offersEnergy;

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
                return isCommanded ? null : confirmAt ?? dueAt;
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
            if (isReading)
            {
                dueAfterReading = Earlier(dueAfterReading, at);
            }
            else
            {
                dueAt = Earlier(dueAt, at);
            }
        }
    }

    public void BeginCommand()
    {
        lock (timing)
        {
            isCommanded = true;
            reportedWhileCommanded = false;
            commandedWhileReading = isReading;
        }
    }

    public void EndCommand()
    {
        lock (timing)
        {
            isCommanded = false;
        }
    }

    public void ConfirmAt(DateTimeOffset at, bool byPushToo)
    {
        lock (timing)
        {
            pushConfirms = byPushToo && (confirmAt is null || pushConfirms);
            confirmAt = at;
            if (reportedWhileCommanded)
            {
                ConfirmFromState();
            }
        }
    }

    public bool TryBeginReading(DateTimeOffset now)
    {
        lock (timing)
        {
            if (isCommanded || (confirmAt ?? dueAt) is not { } due || due > now)
            {
                return false;
            }

            isReading = true;
            commandedWhileReading = false;
            dueAfterReading = null;
        }

        reportedWhileReading = null;
        return true;
    }

    public bool TryFinishReading()
    {
        lock (timing)
        {
            isReading = false;
            if (commandedWhileReading)
            {
                dueAt = dueAfterReading is { } after ? Earlier(dueAt, after) : dueAt;
                return false;
            }

            dueAt = dueAfterReading;
            confirmAt = null;
            return true;
        }
    }

    public void TakeState(JsonNode state)
    {
        State = reportedWhileReading is { } reported ? ThinQJson.Merge(state, reported) : state;
        Offline = false;
        requested = [];
    }

    public void KeepForReading(JsonNode report)
    {
        if (isReading)
        {
            reportedWhileReading = reportedWhileReading is { } before ? ThinQJson.Merge(before, report) : report.DeepClone();
        }
    }

    public void TakeReport(JsonNode report)
    {
        State = ThinQJson.Merge(State!, report);
        KeepForReading(report);
        if (isCommanded)
        {
            reportedWhileCommanded = true;
            return;
        }

        lock (timing)
        {
            if (confirmAt is null)
            {
                requested = [];
            }
            else if (ReportsRequested(report))
            {
                ConfirmFromState();
            }
        }
    }

    public void Remember(JsonObject settings) => requested = ThinQJson.Merge(requested, settings).AsObject();

    public void Redescribe(ThinQListedDevice current, JsonObject read, bool energy)
    {
        Listed = current;
        profile = read;
        profileText = read.ToJsonString();
        ReportsEnergy = energy;
        Units = ThinQUnits.Build(current, read, energy);
        Announced.Clear();
        NextEnergyRead = default;
    }

    public void Rename(ThinQListedDevice current)
    {
        if (current != Listed)
        {
            Listed = current;
            Units = ThinQUnits.Build(current, profile, ReportsEnergy);
        }
    }

    private static DateTimeOffset Earlier(DateTimeOffset? known, DateTimeOffset at) => known is { } before && before < at ? before : at;

    private void ConfirmFromState()
    {
        if (pushConfirms && ThinQJson.Covers(State, requested))
        {
            requested = [];
            confirmAt = null;
        }
    }

    private bool ReportsRequested(JsonNode report) =>
        report is JsonObject reported && requested.Any(entry => reported.ContainsKey(entry.Key));

    public string Signature(ThinQUnit unit, JsonNode state) => $"{unit.FriendlyName}\n{ReportsEnergy}\n{unit.Domain(state)}\n{profileText}";
}
