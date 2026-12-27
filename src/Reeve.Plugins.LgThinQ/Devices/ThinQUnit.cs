using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.LgThinQ.Devices;

internal sealed record ThinQRequest(JsonObject Payload, JsonObject? Requested = null)
{
    public string? MeansDone { get; init; }

    public string? MeansUnclear { get; init; }

    public static ThinQRequest Setting(JsonObject payload) => new(payload, payload.DeepClone().AsObject());
}

internal sealed record ThinQUnitName(string SourceId, string FriendlyName);

internal abstract class ThinQUnit(ThinQUnitName name, IReadOnlyList<ThinQExtra> extras)
{
    public string SourceId { get; } = name.SourceId;

    public string FriendlyName { get; } = name.FriendlyName;

    public bool ReportsEnergy { get; init; }

    protected Guid Id { get; } = new(SHA256.HashData(Encoding.UTF8.GetBytes(name.SourceId)).AsSpan(0, 16));

    public virtual string Domain(JsonNode state) => string.Empty;

    public abstract TypedDiscoveredDevice Describe(JsonNode state);

    public abstract CanonicalDevice? Read(JsonNode state, ThinQEnergy? energy, DateTimeOffset now);

    public abstract IReadOnlyList<ThinQRequest> Translate(DeviceCommand command, JsonNode state);

    protected IReadOnlyCollection<DiscoveredUnmappedProperty> DescribeExtras() =>
        [.. extras.Select(extra => extra.Describe()), .. ReportsEnergy ? ThinQEnergy.Describe() : []];

    protected IReadOnlyList<CanonicalUnmappedProperty> ReadExtras(JsonNode? state, ThinQEnergy? energy) =>
        [.. extras.Select(extra => extra.Read(state)), .. ReportsEnergy ? ThinQEnergy.Read(energy) : []];

    protected NotSupportedException Unsupported(DeviceCommandValue value) =>
        new($"{FriendlyName} does not accept this value of {value.Key}. The command was not sent.");

    protected InvalidOperationException NoReading() =>
        new($"{FriendlyName} has not reported its state yet, so the command was not sent.");

    protected double Within(ThinQRange range, double value, string unit) =>
        range.Snap(value) ?? throw new NotSupportedException(string.Create(
            CultureInfo.InvariantCulture, $"{FriendlyName} accepts values from {range.Min} to {range.Max} {unit}{Exceptions(range)}. The command was not sent."));

    private static string Exceptions(ThinQRange range) =>
        range.Except.Count == 0 ? string.Empty : $", except {string.Join(", ", range.Except.Select(value => value.ToString(CultureInfo.InvariantCulture)))}";

    protected static ThinQRequest Power(ThinQProperty property, bool on) =>
        ThinQRequest.Setting(property.Payload(on ? ThinQMaps.PowerOn : ThinQMaps.PowerOff)) with
        {
            MeansDone = on ? null : Api.ThinQErrors.AlreadyOff,
            MeansUnclear = on ? Api.ThinQErrors.NotInThisState : null,
        };

    protected static bool CanSwitch(ThinQProperty? property) =>
        property is { Writable: true } && property.WriteValues.Contains(ThinQMaps.PowerOn) && property.WriteValues.Contains(ThinQMaps.PowerOff);

    protected static bool? IsOn(string? wire) => wire switch
    {
        ThinQMaps.PowerOn => true,
        ThinQMaps.PowerOff => false,
        _ => null,
    };

    protected static DiscoveredNumericFeature? Reading(ThinQProperty? property, string label, string unit) =>
        property is { Readable: true } ? new DiscoveredNumericFeature(property.Name, label, false, Unit: unit) : null;
}

internal sealed record ThinQExtra(string Resource, string Name, string Label, string? Unit = null)
{
    private string Key => $"{Resource}.{Name}";

    public static IReadOnlyList<ThinQExtra> Offered(JsonNode? properties, params ThinQExtra[] known) =>
        [.. known.Where(extra => ThinQProfile.Find(properties, extra.Resource, extra.Name) is { Readable: true })];

    public DiscoveredUnmappedProperty Describe() => new(Key, Label, false, Unit is null ? "string" : "number", Unit: Unit);

    public CanonicalUnmappedProperty Read(JsonNode? state)
    {
        var value = state.Member(Resource, Name);
        return new CanonicalUnmappedProperty(
            Key, Unit is null ? UnmappedPropertyValueType.String : UnmappedPropertyValueType.Number, value.Text() ?? value?.ToJsonString(), Label, Unit: Unit);
    }
}
