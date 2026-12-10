using System.Globalization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;

namespace Reeve.Plugins.Nut.Canonical;

internal enum NutPowerSource { Measured, Estimated, None }

internal sealed record NutReading(SensorDevice State, NutPowerSource PowerSource);

internal static class NutSensorMapper
{
    private const string NumberKey = "number";

    private const string RealPower = "ups.realpower";
    private const string RealPowerNominal = "ups.realpower.nominal";
    private const string Load = "ups.load";
    private const string Status = "ups.status";
    private const string OutputVoltage = "output.voltage";
    private const string OutputCurrent = "output.current";
    private const string BatteryCharge = "battery.charge";
    private const string BatteryRuntime = "battery.runtime";
    private const string InputVoltage = "input.voltage";
    private const string ApparentPower = "ups.power";

    public static IReadOnlySet<string> SupportedKeys(IReadOnlyDictionary<string, string> vars, int? configuredNominalWatts)
    {
        ArgumentNullException.ThrowIfNull(vars);
        var keys = new HashSet<string>(StringComparer.Ordinal);

        if (vars.ContainsKey(RealPower) || (vars.ContainsKey(Load) && Nominal(vars, configuredNominalWatts) is not null))
        {
            keys.Add(NutStateKeys.Power);
            keys.Add(NutStateKeys.PowerEstimated);
        }

        AddIfPresent(keys, vars, OutputVoltage, NutStateKeys.Voltage);
        AddIfPresent(keys, vars, OutputCurrent, NutStateKeys.Current);
        AddIfPresent(keys, vars, BatteryCharge, NutStateKeys.BatteryLevel);
        AddIfPresent(keys, vars, Status, NutStateKeys.BatteryLow);
        AddIfPresent(keys, vars, Status, NutStateKeys.Status);
        AddIfPresent(keys, vars, Status, NutStateKeys.OnBattery);
        AddIfPresent(keys, vars, BatteryRuntime, NutStateKeys.BatteryRuntime);
        AddIfPresent(keys, vars, InputVoltage, NutStateKeys.InputVoltage);
        AddIfPresent(keys, vars, ApparentPower, NutStateKeys.ApparentPower);
        AddIfPresent(keys, vars, Load, NutStateKeys.Load);
        return keys;
    }

    public static DiscoveredSensorDevice Describe(string sourceId, string friendlyName, IReadOnlySet<string> supportedKeys)
    {
        ArgumentNullException.ThrowIfNull(supportedKeys);

        DiscoveredNumericFeature? Numeric(string key, string name) =>
            supportedKeys.Contains(key) ? new DiscoveredNumericFeature(key, name, IsControllable: false) : null;

        var unmapped = new List<DiscoveredUnmappedProperty>();
        void Declare(string key, string name, string valueType, string? unit = null)
        {
            if (supportedKeys.Contains(key))
            {
                unmapped.Add(new DiscoveredUnmappedProperty(key, name, IsControllable: false, valueType, Unit: unit));
            }
        }

        Declare(NutStateKeys.Status, "UPS Status", "string");
        Declare(NutStateKeys.OnBattery, "On Battery", "boolean");
        Declare(NutStateKeys.BatteryRuntime, "Battery Runtime", NumberKey, "s");
        Declare(NutStateKeys.InputVoltage, "Input Voltage", NumberKey, "V");
        Declare(NutStateKeys.ApparentPower, "Apparent Power", NumberKey, "VA");
        Declare(NutStateKeys.Load, "Load", NumberKey, "%");
        Declare(NutStateKeys.PowerEstimated, "Power Estimated", "boolean");

        return new DiscoveredSensorDevice(
            sourceId, friendlyName, SourceTopic: null,
            BatteryLow: supportedKeys.Contains(NutStateKeys.BatteryLow)
                ? new DiscoveredToggleFeature(NutStateKeys.BatteryLow, "Battery Low", IsControllable: false)
                : null,
            BatteryLevel: Numeric(NutStateKeys.BatteryLevel, "Battery Level"),
            UnmappedProperties: unmapped,
            Power: Numeric(NutStateKeys.Power, "Power"),
            Voltage: Numeric(NutStateKeys.Voltage, "Voltage"),
            Current: Numeric(NutStateKeys.Current, "Current"));
    }

    public static NutReading Map(
        Guid id,
        string sourceId,
        string friendlyName,
        IReadOnlyDictionary<string, string> vars,
        int? configuredNominalWatts,
        DateTimeOffset receivedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(vars);

        var (watts, source) = ResolvePower(vars, configuredNominalWatts);
        var hasStatus = vars.TryGetValue(Status, out var status);
        var statusTokens = hasStatus ? status!.Split(' ', StringSplitOptions.RemoveEmptyEntries) : [];

        var knownStatus = statusTokens.Length > 0;
        bool? batteryLow = knownStatus ? HasToken(statusTokens, "LB") : null;

        var unmapped = new List<CanonicalUnmappedProperty>();
        if (hasStatus)
        {
            unmapped.Add(Property(NutStateKeys.Status, UnmappedPropertyValueType.String, knownStatus ? status : null,
                "UPS Status"));
            unmapped.Add(Property(NutStateKeys.OnBattery, UnmappedPropertyValueType.Boolean,
                knownStatus ? BoolText(HasToken(statusTokens, "OB")) : null, "On Battery"));
        }

        AddNumber(unmapped, vars, BatteryRuntime, NutStateKeys.BatteryRuntime, "Battery Runtime", "s");
        AddNumber(unmapped, vars, InputVoltage, NutStateKeys.InputVoltage, "Input Voltage", "V");
        AddNumber(unmapped, vars, ApparentPower, NutStateKeys.ApparentPower, "Apparent Power", "VA");
        AddNumber(unmapped, vars, Load, NutStateKeys.Load, "Load", "%");

        if (SupportedKeys(vars, configuredNominalWatts).Contains(NutStateKeys.PowerEstimated))
        {
            unmapped.Add(Property(NutStateKeys.PowerEstimated, UnmappedPropertyValueType.Boolean,
                source == NutPowerSource.None ? null : BoolText(source == NutPowerSource.Estimated), "Power Estimated"));
        }

        var state = CanonicalDeviceBuilder.Sensor(id, sourceId, friendlyName)
            .Online()
            .LastUpdated(receivedAtUtc)
            .WithPower(watts: watts, wattHours: null, volts: ParseNumber(vars, OutputVoltage), amperes: ParseNumber(vars, OutputCurrent))
            .WithBattery(levelPercent: ParseNumber(vars, BatteryCharge), low: batteryLow)
            .AddUnmapped(unmapped)
            .Build();

        return new NutReading(state, source);
    }

    private static (double? Watts, NutPowerSource Source) ResolvePower(
        IReadOnlyDictionary<string, string> vars, int? configuredNominalWatts)
    {
        if (ParseNumber(vars, RealPower) is { } measured)
        {
            return (measured, NutPowerSource.Measured);
        }

        if (ParseNumber(vars, Load) is { } load && Nominal(vars, configuredNominalWatts) is { } nominal)
        {
            return (load * nominal / 100.0, NutPowerSource.Estimated);
        }

        return (null, NutPowerSource.None);
    }

    public static string MissingPowerSource(IReadOnlyDictionary<string, string> vars, int? configuredNominalWatts)
    {
        ArgumentNullException.ThrowIfNull(vars);
        var hasLoad = ParseNumber(vars, Load) is not null;
        var hasNominal = Nominal(vars, configuredNominalWatts) is not null;

        var missing = new List<string> { RealPower };
        if (!hasLoad)
        {
            missing.Add(Load);
        }

        if (!hasNominal)
        {
            missing.Add(RealPowerNominal);
        }

        var names = missing.Count == 1
            ? missing[0]
            : $"{string.Join(", ", missing.Take(missing.Count - 1))} or {missing[^1]}";
        return hasLoad
            ? $"UPS reports no usable {names}; set nominalPowerWatts to estimate power from {Load}."
            : $"UPS reports no usable {names}, so power can be neither measured nor estimated.";
    }

    private static double? Nominal(IReadOnlyDictionary<string, string> vars, int? configuredNominalWatts)
    {
        double? nominal = configuredNominalWatts is > 0 ? configuredNominalWatts : ParseNumber(vars, RealPowerNominal);
        return nominal is > 0 ? nominal : null;
    }

    private static double? ParseNumber(IReadOnlyDictionary<string, string> vars, string name) =>
        vars.TryGetValue(name, out var raw)
        && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
        && double.IsFinite(value)
        && value >= 0
            ? value
            : null;

    private static bool HasToken(string[] tokens, string token) =>
        Array.Exists(tokens, t => string.Equals(t, token, StringComparison.Ordinal));

    private static string BoolText(bool value) => value ? "true" : "false";

    private static void AddIfPresent(HashSet<string> keys, IReadOnlyDictionary<string, string> vars, string source, string key)
    {
        if (vars.ContainsKey(source))
        {
            keys.Add(key);
        }
    }

    private static void AddNumber(
        List<CanonicalUnmappedProperty> properties, IReadOnlyDictionary<string, string> vars,
        string source, string key, string name, string unit)
    {
        if (vars.ContainsKey(source))
        {
            properties.Add(Property(key, UnmappedPropertyValueType.Number,
                ParseNumber(vars, source)?.ToString(CultureInfo.InvariantCulture), name, unit));
        }
    }

    private static CanonicalUnmappedProperty Property(
        string key, UnmappedPropertyValueType type, string? value, string name, string? unit = null) =>
        new(key, type, value, name, Writable: false, Unit: unit);
}
