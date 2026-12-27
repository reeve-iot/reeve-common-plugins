using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.LgThinQ.Devices;

internal sealed class HoodControls(JsonNode? profile)
{
    public ThinQProperty? Fan { get; } = ThinQProfile.Find(profile, "ventilation", "fanSpeed");

    public ThinQProperty? Lamp { get; } = ThinQProfile.Find(profile, "lamp", "lampBrightness");

    public static ThinQRange? Range(ThinQProperty? property) => property?.WriteRange ?? property?.ReadRange;

    public static double? Level(ThinQProperty? property, JsonNode state) =>
        property is null ? null : state.Member(property.Resource, property.Name).Number();

    public static int? Percent(ThinQRange? range, double? level) =>
        range is null || level is not { } value ? null : (int)Math.Clamp((value - range.Min) * 100 / (range.Max - range.Min), 0, 100);

    public static double LevelFor(ThinQRange range, double percent)
    {
        if (percent <= 0)
        {
            return range.Min;
        }

        var wanted = range.Min + ((range.Max - range.Min) * Math.Min(percent, 100) / 100);
        return Levels(range).Where(level => level > range.Min).OrderBy(level => Math.Abs(level - wanted)).ThenByDescending(level => level).FirstOrDefault(range.Max);
    }

    public static double Lowest(ThinQRange range) => Levels(range).FirstOrDefault(level => level > range.Min, range.Max);

    private static IEnumerable<double> Levels(ThinQRange range)
    {
        for (var level = range.Min; level <= range.Max; level += range.Step)
        {
            if (range.Snap(level) is { } allowed)
            {
                yield return allowed;
            }
        }
    }

    public static double PercentStep(ThinQRange range)
    {
        var step = range.Step * 100 / (range.Max - range.Min);
        return double.IsInteger(step) ? step : 1;
    }

    public JsonObject? Payload(ThinQProperty changed, double level, JsonNode state)
    {
        var payload = new JsonObject();
        foreach (var property in new[] { Fan, Lamp }.OfType<ThinQProperty>().Where(property => property.Writable))
        {
            if ((property == changed ? level : Level(property, state)) is not { } value)
            {
                return null;
            }

            payload[property.Resource] = new JsonObject { [property.Name] = ThinQRange.Wire(value) };
        }

        return payload;
    }
}

internal sealed class HoodFanUnit(ThinQUnitName name, HoodControls controls) : ThinQUnit(name, [])
{
    private readonly ThinQProperty speed = controls.Fan!;
    private readonly ThinQRange? range = HoodControls.Range(controls.Fan);

    public override TypedDiscoveredDevice Describe(JsonNode state)
    {
        var writable = speed is { Writable: true, WriteRange: not null };
        return new DiscoveredFanDevice(SourceId, FriendlyName, null,
            State: new DiscoveredToggleFeature("isOn", "Power", writable),
            SpeedPercent: range is null ? null : new DiscoveredNumericFeature("percent", "Speed", writable, 0, 100, HoodControls.PercentStep(range), "%"),
            UnmappedProperties: DescribeExtras());
    }

    public override CanonicalDevice? Read(JsonNode state, ThinQEnergy? energy, DateTimeOffset now)
    {
        var percent = HoodControls.Percent(range, HoodControls.Level(speed, state));
        return percent is null ? null : new FanDevice(Id, SourceId, FriendlyName, true, now, IsOn: percent > 0, Percent: percent,
            UnmappedProperties: ReadExtras(state, energy));
    }

    public override IReadOnlyList<ThinQRequest> Translate(DeviceCommand command, JsonNode state) =>
        [HoodCommand.Build(command, "fan.isOn", "fan.percent", speed, controls, state, turnOn: HoodControls.Lowest, Unsupported, NoReading)];
}

internal sealed class HoodLampUnit(ThinQUnitName name, HoodControls controls) : ThinQUnit(name, [])
{
    private readonly ThinQProperty lamp = controls.Lamp!;
    private readonly ThinQRange? range = HoodControls.Range(controls.Lamp);

    public override TypedDiscoveredDevice Describe(JsonNode state)
    {
        var writable = lamp is { Writable: true, WriteRange: not null };
        return new DiscoveredLightDevice(SourceId, FriendlyName, null,
            State: new DiscoveredToggleFeature("isOn", "Power", writable),
            Brightness: range is null ? null : new DiscoveredNumericFeature("brightness", "Brightness", writable, 0, 100, HoodControls.PercentStep(range), "%"),
            UnmappedProperties: DescribeExtras());
    }

    public override CanonicalDevice? Read(JsonNode state, ThinQEnergy? energy, DateTimeOffset now)
    {
        var percent = HoodControls.Percent(range, HoodControls.Level(lamp, state));
        return percent is null ? null : new LightDevice(Id, SourceId, FriendlyName, true, now, IsOn: percent > 0, Brightness: percent,
            UnmappedProperties: ReadExtras(state, energy));
    }

    public override IReadOnlyList<ThinQRequest> Translate(DeviceCommand command, JsonNode state) =>
        [HoodCommand.Build(command, "light.isOn", "light.brightness", lamp, controls, state, turnOn: level => level.Max, Unsupported, NoReading)];
}

internal static class HoodCommand
{
    public static ThinQRequest Build(
        DeviceCommand command, string onKey, string percentKey, ThinQProperty property, HoodControls controls, JsonNode state,
        Func<ThinQRange, double> turnOn, Func<DeviceCommandValue, Exception> unsupported, Func<Exception> noReading)
    {
        double? level = null;
        foreach (var value in command.Values.OrderBy(value => value.Key != percentKey))
        {
            level = (value.Key, property.WriteRange) switch
            {
                (_, { } range) when value.Key == percentKey && value.NumberValue is { } percent => HoodControls.LevelFor(range, percent),
                (_, { } range) when value.Key == onKey && value.BoolValue == false => range.Min,
                (_, { } range) when value.Key == onKey && value.BoolValue == true => level > range.Min ? level : turnOn(range),
                _ => throw unsupported(value),
            };
        }

        return level is { } chosen
            ? controls.Payload(property, chosen, state) is { } payload ? ThinQRequest.Setting(payload) : throw noReading()
            : throw new NotSupportedException("The command carries no value, so it was not sent.");
    }
}
