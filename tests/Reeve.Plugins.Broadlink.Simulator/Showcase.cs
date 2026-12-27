using System.Net;

namespace Reeve.Plugins.Broadlink.Simulator;

public static class Showcase
{
    public static readonly byte[] LearnableCode = Convert.FromBase64String("JgAMAAABKJMTEhM3EwANBQ==");

    public static IReadOnlyList<string> Kinds { get; } =
    [
        "sp2", "sp2s", "sp3", "sp3s", "sp4", "sp4b", "mp1", "mp1s", "bg1", "a1", "a2",
        "rmmini", "rmpro", "rmminib", "rm4mini", "rm4pro", "rm5plus",
    ];

    public static SimulatedDevice Create(string kind, IPAddress address, int port)
    {
        (ushort ProductId, DeviceBehaviour Behaviour) made = kind switch
        {
            "sp2" => (0x2720, new PlugBehaviour(PlugGeneration.Plain) { On = true }),
            "sp2s" => (0x2711, new PlugBehaviour(PlugGeneration.MeteredS2) { On = true, Watts = 42.5 }),
            "sp3" => (0x2733, new PlugBehaviour(PlugGeneration.NightLight) { On = false, NightLight = true }),
            "sp3s" => (0x947a, new PlugBehaviour(PlugGeneration.MeteredS3) { On = true, Watts = 123.45 }),
            "sp4" => (0x7579, Json(false, """{"pwr":1,"ntlight":0,"indicator":1,"ntlbrightness":50,"maxworktime":0,"childlock":0}""")),
            "sp4b" => (0x618b, Json(true, """{"pwr":0,"ntlight":0,"indicator":1,"ntlbrightness":50,"maxworktime":0,"childlock":0,"current":1234,"volt":230100,"power":283930,"totalconsum":12340,"overload":16000}""")),
            "mp1" => (0x4eb5, new StripBehaviour(false) { Sockets = 0b0101 }),
            "mp1s" => (0x4ef7, new StripBehaviour(true) { Sockets = 0b1010, Volts = 230.5, Amperes = 1.2345, Watts = 283.45, KilowattHours = 1234.56 }),
            "bg1" => (0x51e3, Json(true, """{"pwr":1,"pwr1":1,"pwr2":0,"maxworktime":0,"maxworktime1":0,"maxworktime2":0,"idcbrightness":50}""")),
            "a1" => (0x2714, new ClimateSensorBehaviour { Temperature = 21.4, Humidity = 48.7, Light = 2, AirQuality = 1, Noise = 0 }),
            "a2" => (0x4f60, new ParticleSensorBehaviour { Temperature = 22, Humidity = 51, Pm10 = 14, Pm25 = 9, Pm1 = 6 }),
            "rmmini" => (0x2737, new RemoteBehaviour(false, RemoteSensors.None, false)),
            "rmpro" => (0x2787, new RemoteBehaviour(false, RemoteSensors.TemperatureTenths, true) { Temperature = 23.4 }),
            "rmminib" => (0x5f36, new RemoteBehaviour(true, RemoteSensors.None, false)),
            "rm4mini" => (0x51da, new RemoteBehaviour(true, RemoteSensors.TemperatureAndHumidityHundredths, false)),
            "rm4pro" => (0x6026, new RemoteBehaviour(true, RemoteSensors.TemperatureAndHumidityHundredths, true) { Temperature = 24.56, Humidity = 45.67 }),
            "rm5plus" => (0x5224, new RemoteBehaviour(true, RemoteSensors.None, false)),
            "lb1" => (0x60c8, new ClimateSensorBehaviour()),
            "unknown" => (0x9999, new ClimateSensorBehaviour()),
            _ => throw new ArgumentException($"Unknown device kind '{kind}'."),
        };

        var index = (byte)(Kinds.ToList().IndexOf(kind) + 1);
        return new SimulatedDevice(address, port, made.ProductId, [0x34, 0xea, 0x34, 0x00, 0x00, index], $"Sim {kind}", made.Behaviour);
    }

    private static JsonPlugBehaviour Json(bool lengthPrefixed, string state)
    {
        var behaviour = new JsonPlugBehaviour(lengthPrefixed);
        foreach (var (key, value) in System.Text.Json.Nodes.JsonNode.Parse(state)!.AsObject())
        {
            behaviour.State[key] = value!.DeepClone();
        }

        return behaviour;
    }
}
