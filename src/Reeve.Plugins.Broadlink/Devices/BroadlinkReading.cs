namespace Reeve.Plugins.Broadlink.Devices;

internal sealed record BroadlinkReading
{
    public IReadOnlyList<bool> Channels { get; init; } = [];

    public double? PowerWatts { get; init; }

    public double? Volts { get; init; }

    public double? Amperes { get; init; }

    public double? EnergyKilowattHours { get; init; }

    public double? OverloadAmperes { get; init; }

    public double? TemperatureCelsius { get; init; }

    public double? HumidityPercent { get; init; }

    public double? Pm1 { get; init; }

    public double? Pm25 { get; init; }

    public double? Pm10 { get; init; }

    public int? LightLevel { get; init; }

    public int? AirQualityLevel { get; init; }

    public int? NoiseLevel { get; init; }
}
