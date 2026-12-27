namespace Reeve.Plugins.Reolink.Simulator;

public sealed class SimulatedDevice
{
    public const string DefaultMac = "ec:71:db:00:00:01";

    public required string Name { get; set; }
    public required string Model { get; init; }
    public required string Type { get; init; }
    public string Serial { get; init; } = "00000000065536";
    public string Uid { get; init; } = "95270000SIMULATR";
    public string Mac { get; init; } = DefaultMac;
    public string HardwareVersion { get; init; } = "IPC_SIM";
    public string FirmwareVersion { get; init; } = "v3.1.0.2347_23061923";
    public int RtspPort { get; init; } = 554;
    public bool RtspEnabled { get; set; } = true;
    public string Username { get; init; } = "admin";
    public string Password { get; init; } = "sim-password";
    public required List<SimulatedChannel> Channels { get; init; }

    public static SimulatedDevice Create(string profile) => profile switch
    {
        "camera" => Camera(),
        "doorbell" => Doorbell(),
        "nvr" => Nvr(),
        _ => throw new ArgumentException($"Unknown profile '{profile}'. Known profiles: camera, doorbell, nvr."),
    };

    public static SimulatedDevice Camera(string mac = DefaultMac) => new()
    {
        Mac = mac,
        Name = "Driveway",
        Model = "RLC-823A",
        Type = "IPC",
        HardwareVersion = "IPC_523128M8MP",
        Channels =
        [
            new SimulatedChannel
            {
                Index = 0,
                Name = "Driveway",
                Model = "RLC-823A",
                HasInfraredLights = true,
                HasFloodlight = true,
                HasStatusLed = true,
                HasSiren = true,
                ZoomRange = (0, 33),
                PtzType = 2,
                ZoomPosition = 11,
                AiClasses = ["people", "vehicle", "dog_cat"],
                Presets = [new SimulatedPreset(0, "Gate"), new SimulatedPreset(1, "Garage"), new SimulatedPreset(2, "pos3", Enabled: false)],
            },
        ],
    };

    public static SimulatedDevice Doorbell() => new()
    {
        Name = "Front door",
        Model = "Reolink Video Doorbell PoE",
        Type = "IPC",
        HardwareVersion = "DB_566128M5MP_P",
        FirmwareVersion = "v3.0.0.3215_23110300",
        Channels =
        [
            new SimulatedChannel
            {
                Index = 0,
                Name = "Front door",
                Model = "Reolink Video Doorbell PoE",
                HasInfraredLights = true,
                HasStatusLed = true,
                HasSiren = true,
                IsDoorbell = true,
                AiClasses = ["people", "package"],
            },
        ],
    };

    public static SimulatedDevice Nvr(string mac = DefaultMac) => new()
    {
        Mac = mac,
        Name = "Recorder",
        Model = "RLN8-410",
        Type = "NVR",
        HardwareVersion = "N3MB01",
        FirmwareVersion = "v3.3.0.282_23103128",
        Channels =
        [
            new SimulatedChannel
            {
                Index = 0,
                Name = "Garden",
                Model = "RLC-810A",
                HasInfraredLights = true,
                HasStatusLed = true,
                AiClasses = ["people", "vehicle", "dog_cat"],
            },
            new SimulatedChannel
            {
                Index = 1,
                Name = "Yard",
                Model = "RLC-510A",
                HasInfraredLights = true,
                AnswersGetEvents = false,
                AiClasses = ["people", "vehicle"],
            },
            new SimulatedChannel
            {
                Index = 2,
                Name = "Shed",
                Model = "RLC-520A",
                Online = false,
                HasInfraredLights = true,
            },
        ],
    };
}
