using System.Text.Json.Nodes;
using Reeve.Plugins.LgThinQ.Api;
using Reeve.Plugins.LgThinQ.Devices;

namespace Reeve.Plugins.LgThinQ;

internal sealed class ThinQAppliance(ThinQListedDevice listed, JsonObject profile, bool reportsEnergy)
{
    private readonly string profileText = profile.ToJsonString();

    public ThinQListedDevice Listed { get; private set; } = listed;

    public IReadOnlyList<ThinQUnit> Units { get; private set; } = ThinQUnits.Build(listed, profile, reportsEnergy);

    public bool ReportsEnergy { get; } = reportsEnergy;

    public Dictionary<string, string> Announced { get; } = new(StringComparer.Ordinal);

    public JsonNode? State { get; set; }

    public ThinQEnergy? Energy { get; set; }

    public DateTimeOffset NextEnergyRead { get; set; }

    public bool StateDue { get; set; } = true;

    public bool Subscribed { get; set; }

    public int TimesMissing { get; set; }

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
