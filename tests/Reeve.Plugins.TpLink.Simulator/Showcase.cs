using System.Net;

namespace Reeve.Plugins.TpLink.Simulator;

public static class Showcase
{
    public static IReadOnlyList<string> Kinds { get; } =
    [
        "hs100", "hs110", "hs110-old", "hs200", "hs220", "hs300", "lb130", "kl430",
        "ep25-klap1", "ep25-klap2", "p100", "p110", "p110-passthrough", "p100-passthrough2", "p300", "p304m", "s500d", "l510", "l530",
    ];

    public static SimulatedDevice Create(string kind, IPAddress address, Ports ports, byte lastMacByte = 1)
    {
        byte[] mac = [0x02, 0x00, 0x5E, 0x10, 0x00, lastMacByte];
        SimulatedDevice Device(DeviceFace face, Speech speech, int login = 2) => new(face, speech, address, ports, login);

        return kind switch
        {
            "hs100" => Device(new() { Model = "HS100(EU)", Name = "Kettle", Mac = mac }, Speech.Kasa),
            "hs110" => Device(new() { Model = "HS110(EU)", Name = "Washer", Mac = mac, Metered = true }, Speech.Kasa),
            "hs110-old" => Device(new() { Model = "HS110(EU)", Name = "Dryer", Mac = mac, Metered = true, OldMeterUnits = true }, Speech.Kasa),
            "hs200" => Device(new() { Model = "HS200(US)", Name = "Hall", Mac = mac, DeviceName = "Smart Wi-Fi Light Switch" }, Speech.Kasa),
            "hs220" => Device(new() { Model = "HS220(US)", Name = "Dining", Mac = mac, DeviceName = "Smart Wi-Fi Dimmer", IsLight = true, IsDimmer = true, Dims = true }, Speech.Kasa),
            "hs300" => Device(new() { Model = "HS300(US)", Name = "Desk strip", Mac = mac, Metered = true, Sockets = Row(6) }, Speech.Kasa),
            "lb130" => Device(new() { Model = "LB130(US)", Name = "Lamp", Mac = mac, IsLight = true, Dims = true, Colours = true, Whites = true, Metered = true, Kelvin = 2700 }, Speech.Kasa),
            "kl430" => Device(new() { Model = "KL430(US)", Name = "Shelf", Mac = mac, IsLight = true, Dims = true, Colours = true, Whites = true, Metered = true, Length = 16, Hue = 120, Saturation = 80 }, Speech.Kasa),
            "ep25-klap1" => Device(new() { Model = "EP25(US)", Name = "Fan", Mac = mac, Metered = true }, Speech.KlapWithKasa, 1),
            "ep25-klap2" => Device(new() { Model = "EP25(US)", Name = "Heater", Mac = mac, Metered = true }, Speech.KlapWithKasa),
            "p100" => Device(new() { Model = "P100", Name = "Radio", Mac = mac }, Speech.Klap),
            "p110" => Device(new() { Model = "P110", Name = "Fridge", Mac = mac, Metered = true }, Speech.Klap),
            "p110-passthrough" => Device(new() { Model = "P110", Name = "Freezer", Mac = mac, Metered = true, OldMeterUnits = true }, Speech.Passthrough, 1),
            "p100-passthrough2" => Device(new() { Model = "P100", Name = "Toaster", Mac = mac }, Speech.Passthrough),
            "p300" => Device(new() { Model = "P300", Name = "Media strip", Mac = mac, Sockets = Row(3) }, Speech.Klap),
            "p304m" => Device(new() { Model = "P304M", Name = "Rack strip", Mac = mac, Metered = true, Sockets = Row(6) }, Speech.Klap),
            "s500d" => Device(new() { Model = "S500D", Name = "Stairs", Mac = mac, SmartType = "SMART.TAPOSWITCH", IsLight = true, IsDimmer = true, Dims = true }, Speech.Klap),
            "l510" => Device(new() { Model = "L510", Name = "Cellar", Mac = mac, SmartType = "SMART.TAPOBULB", IsLight = true, Dims = true }, Speech.Klap),
            "l530" => Device(new() { Model = "L530", Name = "Sofa", Mac = mac, SmartType = "SMART.TAPOBULB", IsLight = true, Dims = true, Colours = true, Whites = true, Kelvin = 4000 }, Speech.Klap),
            _ => throw new ArgumentException($"Unknown device kind '{kind}'. Known kinds: {string.Join(", ", Kinds)}."),
        };
    }

    private static List<Socket> Row(int count) =>
        [.. Enumerable.Range(0, count).Select(at => new Socket(at.ToString("00"), $"Socket {at + 1}") { Meter = new(1_000 * (at + 1), 229_800, 10 * (at + 1), 100 * (at + 1)) })];
}
