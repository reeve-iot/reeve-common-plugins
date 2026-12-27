namespace Reeve.Plugins.TpLink.Simulator;

public sealed record Meter(int Milliwatts, int Millivolts, int Milliamperes, int WattHours);

public sealed class Socket(string id, string name)
{
    public string Id { get; } = id;

    public string Name { get; } = name;

    public bool On { get; set; }

    public Meter Meter { get; set; } = new(0, 229_800, 0, 0);
}

public sealed class DeviceFace
{
    public required string Model { get; init; }

    public required string Name { get; set; }

    public required byte[] Mac { get; init; }

    public string DeviceName { get; init; } = "Smart Wi-Fi Plug";

    public string SmartType { get; init; } = "SMART.TAPOPLUG";

    public bool IsLight { get; init; }

    public bool IsDimmer { get; init; }

    public bool Dims { get; init; }

    public bool Colours { get; init; }

    public bool Whites { get; init; }

    public int Length { get; init; }

    public bool Metered { get; init; }

    public bool OldMeterUnits { get; init; }

    public List<Socket> Sockets { get; init; } = [];

    public bool On { get; set; }

    public int Brightness { get; set; } = 60;

    public int Hue { get; set; }

    public int Saturation { get; set; }

    public int Kelvin { get; set; }

    public Meter Meter { get; set; } = new(12_345, 230_100, 54, 1_204);

    public string DeviceId => "8012" + Convert.ToHexString(Mac) + "0000000000000000000000AA";

    public string MacText(string separator) => string.Join(separator, Mac.Select(part => part.ToString("X2")));
}
