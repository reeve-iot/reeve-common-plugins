namespace Reeve.Plugins.TpLink.Devices;

internal enum DeviceKind
{
    Outlet,
    Switch,
    Light,
}

internal sealed record MeterReading(double? Watts, double? Volts, double? Amperes, double? WattHours)
{
    public static MeterReading? Sum(IReadOnlyList<MeterReading?> meters) =>
        meters.Count == 0 || meters.Any(meter => meter is null)
            ? null
            : new MeterReading(
                Total(meters.Select(meter => meter!.Watts)),
                meters[0]!.Volts,
                Total(meters.Select(meter => meter!.Amperes)),
                Total(meters.Select(meter => meter!.WattHours)));

    private static double? Total(IEnumerable<double?> parts)
    {
        double sum = 0;
        foreach (var part in parts)
        {
            if (part is not { } value)
            {
                return null;
            }

            sum += value;
        }

        return Math.Round(sum, 6);
    }
}

internal sealed record SocketReading(int Number, string Name, bool IsOn, string? WireId = null, MeterReading? Meter = null);

internal sealed record HueSaturation(int Hue, int Saturation);

internal sealed record KelvinRange(int Min, int Max);

internal sealed record LightAbilities(bool Dims, bool Colours, KelvinRange? Kelvins);

internal sealed record LightReading(LightAbilities Abilities, bool IsOn, int? Brightness, int? Kelvin, HueSaturation? Color, string? Service = null);

internal sealed record DeviceReading(
    string Mac,
    string Model,
    string Name,
    string? Firmware,
    DeviceKind Kind,
    IReadOnlyList<SocketReading> Sockets,
    LightReading? Light,
    MeterReading? Meter);
