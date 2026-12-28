using System.Globalization;
using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.LgThinQ.Devices;

internal sealed record ThinQEnergy(DateOnly Day, double? OnDay, double? InMonth, double? InPreviousMonth)
{
    public const string Property = "energyUsage";

    private const string DayKey = "energy.lastDay";
    private const string DateKey = "energy.lastDayDate";
    private const string MonthKey = "energy.thisMonth";
    private const string PreviousMonthKey = "energy.lastMonth";
    private const string WattHours = "Wh";

    private static readonly TimeSpan WestmostOffset = TimeSpan.FromHours(12);

    public static DateOnly LastFinishedDay(DateTimeOffset now) =>
        DateOnly.FromDateTime((now - WestmostOffset).UtcDateTime).AddDays(-1);

    public static double? Sum(JsonObject? result)
    {
        var readings = (result?["dataList"] as JsonArray)?.OfType<JsonObject>().Select(entry => entry[Property].Number()).OfType<double>().ToList();
        return readings is { Count: > 0 } ? readings.Sum() : null;
    }

    public static IEnumerable<DiscoveredUnmappedProperty> Describe() =>
    [
        new(DayKey, "Energy on the last full day", false, "number", Unit: WattHours),
        new(DateKey, "Last full day", false, "string"),
        new(MonthKey, "Energy this month", false, "number", Unit: WattHours),
        new(PreviousMonthKey, "Energy last month", false, "number", Unit: WattHours),
    ];

    public static IEnumerable<CanonicalUnmappedProperty> Read(ThinQEnergy? energy) =>
    [
        Usage(DayKey, "Energy on the last full day", energy?.OnDay),
        new(DateKey, UnmappedPropertyValueType.String, energy?.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "Last full day"),
        Usage(MonthKey, "Energy this month", energy?.InMonth),
        Usage(PreviousMonthKey, "Energy last month", energy?.InPreviousMonth),
    ];

    private static CanonicalUnmappedProperty Usage(string key, string label, double? value) =>
        new(key, UnmappedPropertyValueType.Number, value?.ToString(CultureInfo.InvariantCulture), label, Unit: WattHours);
}
