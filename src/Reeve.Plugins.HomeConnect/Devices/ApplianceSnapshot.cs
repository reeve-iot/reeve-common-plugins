using System.Collections.Immutable;
using System.Text.Json;
using Reeve.Plugins.HomeConnect.Protocol;

namespace Reeve.Plugins.HomeConnect.Devices;

internal sealed record ApplianceInfo(string Id, string Name, string Type, string Brand, string Number, bool Connected)
{
    public static ApplianceInfo? Read(JsonElement appliance)
    {
        string Text(string name) => HomeConnectJson.Member(appliance, name).Text()?.Trim() ?? "";
        var id = Text("haId");
        if (id.Length == 0)
        {
            return null;
        }

        var (name, type, brand) = (Text("name"), Text("type"), Text("brand"));
        return new ApplianceInfo(
            id, name.Length > 0 ? name : $"{brand} {type}".Trim(), type, brand, Text("enumber"),
            HomeConnectJson.Member(appliance, "connected").Flag() is true);
    }
}

internal sealed record ItemLimits(double? Min, double? Max, double? Step, ImmutableArray<string> Allowed, bool Writable)
{
    public static ItemLimits Unknown { get; } = new(null, null, null, [], true);
}

internal sealed record ApplianceItem(string Key, JsonElement? Value, string? Name, string? Unit, ItemLimits? Limits)
{
    public DateTimeOffset? InDoubtSince { get; init; }

    public string? Text => Value.Text();

    public double? Number => Value.Number();

    public bool? Flag => Value.Flag();

    public static ApplianceItem? Read(JsonElement item)
    {
        if (HomeConnectJson.Member(item, "key").Text() is not { Length: > 0 } key)
        {
            return null;
        }

        var value = HomeConnectJson.Member(item, "value");
        return new ApplianceItem(
            key, value is { ValueKind: JsonValueKind.Null } ? null : value,
            HomeConnectJson.Member(item, "name").Text(), HomeConnectJson.Member(item, "unit").Text(),
            HomeConnectJson.Member(item, "constraints") is { } limits ? ReadLimits(limits) : null);
    }

    private static ItemLimits ReadLimits(JsonElement limits)
        => new(
            HomeConnectJson.Member(limits, "min").Number(), HomeConnectJson.Member(limits, "max").Number(),
            HomeConnectJson.Member(limits, "stepsize").Number(),
            [.. HomeConnectJson.List(limits, "allowedvalues")
                .Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!)],
            HomeConnectJson.Member(limits, "access").Text() is null or "readWrite");

    public ApplianceItem After(ApplianceItem? earlier)
        => earlier is null
            ? this
            : this with { Name = Name ?? earlier.Name, Unit = Unit ?? earlier.Unit, Limits = Limits ?? earlier.Limits };
}

internal sealed record ProgramEntry(string Key, string? Execution, bool Available = true)
{
    public bool CanSelect => Available && (Execution is null or "selectonly" or "selectandstart");

    public bool CanStart => Available && (Execution is null or "startonly" or "selectandstart");
}

internal enum PropertyKind
{
    Text,
    Number,
    Flag,
    Token,
}

internal sealed record PropertyShape(PropertyKind Kind, string Name, string? Unit);

internal sealed record ApplianceSnapshot(ApplianceInfo Info)
{
    private static readonly ImmutableDictionary<string, ApplianceItem> NoItems =
        ImmutableDictionary.Create<string, ApplianceItem>(StringComparer.Ordinal);

    public bool Online { get; init; }

    public bool IsRead { get; init; }

    public bool ProgramIsKnown { get; init; }

    public ImmutableHashSet<string> Parts { get; init; } = ImmutableHashSet.Create<string>(StringComparer.Ordinal);

    public ImmutableHashSet<string> Refused { get; init; } = ImmutableHashSet.Create<string>(StringComparer.Ordinal);

    public ImmutableDictionary<string, ApplianceItem> Status { get; init; } = NoItems;

    public ImmutableDictionary<string, ApplianceItem> Settings { get; init; } = NoItems;

    public ImmutableDictionary<string, ApplianceItem> Events { get; init; } = NoItems;

    public ImmutableDictionary<string, ApplianceItem> Options { get; init; } = NoItems;

    public ImmutableArray<ProgramEntry> Programs { get; init; } = [];

    public ImmutableHashSet<string> Commands { get; init; } = ImmutableHashSet.Create<string>(StringComparer.Ordinal);

    public ImmutableSortedDictionary<string, PropertyShape> Properties { get; init; } =
        ImmutableSortedDictionary.Create<string, PropertyShape>(StringComparer.Ordinal);

    public DateTimeOffset RemainingAt { get; init; }

    public string? OperationState
        => Status.GetValueOrDefault(ApplianceKeys.OperationState)?.Text is { } state ? ApplianceKeys.LastSegment(state) : null;

    public string? ActiveProgram => Events.GetValueOrDefault(ApplianceKeys.ActiveProgram)?.Text;

    public string? SelectedProgram => Events.GetValueOrDefault(ApplianceKeys.SelectedProgram)?.Text;

    public string? CurrentProgram
    {
        get
        {
            var program = ActiveProgram ?? SelectedProgram;
            return program?.StartsWith(ApplianceKeys.FavoritePrefix, StringComparison.Ordinal) is true
                ? Events.GetValueOrDefault(ApplianceKeys.BaseProgram)?.Text ?? program
                : program;
        }
    }

    public bool ProgramIsUnderWay => OperationState is "Run" or "Pause" or "Finished";

    public ApplianceSnapshot WithPart(string part) => this with { Parts = Parts.Add(part) };

    public ApplianceSnapshot WithStatus(IEnumerable<ApplianceItem> items)
        => Learn(this with { Status = Merge(Status, items) }, items);

    public ApplianceSnapshot WithSettings(IEnumerable<ApplianceItem> items)
        => Learn(this with { Settings = Merge(Settings, items) }, items);

    public ApplianceSnapshot WithEvents(IEnumerable<ApplianceItem> items, DateTimeOffset now)
    {
        var merged = this with { Events = Merge(Events, items) };
        if (items.Any(item => item.Key.StartsWith(ApplianceKeys.RemainingTime, StringComparison.Ordinal)))
        {
            merged = merged with { RemainingAt = now };
        }

        if (items.Any(item => item.Key == ApplianceKeys.ActiveProgram))
        {
            merged = merged with { ProgramIsKnown = true };
        }

        return Learn(merged, items);
    }

    public ApplianceSnapshot WithoutProgramState()
        => this with
        {
            Events = Events.RemoveRange(Events.Keys.Where(key => !ApplianceKeys.IsEvent(key))),
        };

    public ApplianceSnapshot WithoutValues()
        => this with
        {
            Status = Emptied(Status),
            Settings = Emptied(Settings),
            Events = Emptied(Events.RemoveRange(Events.Keys.Where(ApplianceKeys.IsEvent)))
                .AddRange(Events.Where(item => ApplianceKeys.IsEvent(item.Key))),
            ProgramIsKnown = false,
        };

    private static ImmutableDictionary<string, ApplianceItem> Emptied(ImmutableDictionary<string, ApplianceItem> items)
        => items.ToImmutableDictionary(item => item.Key, item => item.Value with { Value = null }, StringComparer.Ordinal);

    public ApplianceSnapshot WithoutProgress()
        => this with
        {
            Events = Events.RemoveRange(Events.Keys.Where(key =>
                Array.Exists(ApplianceKeys.ProgressKeys, progress =>
                    key == progress || key.StartsWith(progress + ApplianceKeys.AutoCounting, StringComparison.Ordinal)))),
        };

    public double? RemainingSeconds(DateTimeOffset now)
    {
        if (!ProgramIsUnderWay || Events.GetValueOrDefault(ApplianceKeys.RemainingTime)?.Number is not { } remaining)
        {
            return null;
        }

        return Math.Clamp(remaining + (CountingRate * Math.Max(0, (now - RemainingAt).TotalSeconds)), 0, 259_200);
    }

    public double CountingRate
        => Events.GetValueOrDefault(ApplianceKeys.RemainingTime + ".AutoCountingDeltaPerSecond")?.Number
           ?? (Events.GetValueOrDefault(ApplianceKeys.RemainingTime + ".AutoCountingDown")?.Flag is true
               || Events.GetValueOrDefault(ApplianceKeys.RemainingTime + ApplianceKeys.AutoCounting)?.Flag is true
                   ? -1
                   : 0);

    private static ImmutableDictionary<string, ApplianceItem> Merge(
        ImmutableDictionary<string, ApplianceItem> known, IEnumerable<ApplianceItem> items)
    {
        var merged = known.ToBuilder();
        foreach (var item in items)
        {
            merged[item.Key] = item.After(merged.GetValueOrDefault(item.Key));
        }

        return merged.ToImmutable();
    }

    private static ApplianceSnapshot Learn(ApplianceSnapshot snapshot, IEnumerable<ApplianceItem> items)
    {
        var properties = snapshot.Properties;
        foreach (var item in items)
        {
            if (ApplianceProperties.ShapeOf(item) is { } shape && !properties.ContainsKey(item.Key))
            {
                properties = properties.Add(item.Key, shape);
            }
        }

        return snapshot with { Properties = properties };
    }
}
