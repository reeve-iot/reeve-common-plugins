using Reeve.Plugins.BambuLab.Protocol;

namespace Reeve.Plugins.BambuLab.Canonical;

internal static class BambuDevices
{
    private static readonly int[] PossibleAmsIds = [0, 1, 2, 3, 16, 32, 36, .. Enumerable.Range(128, 8)];

    public static string Printer(string serial) => $"bambu:{serial}";

    public static string ChamberLight(string serial) => $"bambu:{serial}:chamber-light";

    public static string Fan(string serial, BambuFan fan) => $"bambu:{serial}:fan:{FanSlug(fan)}";

    public static string Ams(string serial, int id) => $"bambu:{serial}:ams:{id}";

    public static string Camera(string serial) => $"bambu:{serial}:camera";

    public static IEnumerable<string> EveryPossible(string serial) =>
    [
        Printer(serial),
        ChamberLight(serial),
        .. Enum.GetValues<BambuFan>().Select(fan => Fan(serial, fan)),
        .. PossibleAmsIds.Select(id => Ams(serial, id)),
        Camera(serial),
    ];

    public static string FanName(BambuFan fan) => fan switch
    {
        BambuFan.PartCooling => "part cooling fan",
        BambuFan.Auxiliary => "auxiliary fan",
        _ => "chamber fan",
    };

    public static string AmsName(AmsReading ams) =>
        ams.RackModel ?? (ams.Id >= 128 ? $"AMS HT {ams.Id - 127}" : $"AMS {ams.Id + 1}");

    private static string FanSlug(BambuFan fan) => fan switch
    {
        BambuFan.PartCooling => "part-cooling",
        BambuFan.Auxiliary => "auxiliary",
        _ => "chamber",
    };
}

internal static class BambuKeys
{
    public const string OperationalState = "appliance.operationalState";
    public const string Command = "appliance.command";
    public const string Mode = "appliance.mode";
    public const string Phase = "appliance.phase";
    public const string RemainingTime = "appliance.remainingTime";
    public const string Error = "appliance.error";
    public const string ChannelPath = "appliance";
    public const string TargetTemperature = "targetTemperature";
    public const string CurrentTemperature = "currentTemperature";
    public const string LightIsOn = "light.isOn";
    public const string FanIsOn = "fan.isOn";
    public const string FanPercent = "fan.percent";
    public const string SensorTemperature = "sensor.temperature";
    public const string SensorHumidity = "sensor.humidity";

    public const string PrintStatus = "bambu.printStatus";
    public const string Progress = "bambu.progress";
    public const string CurrentLayer = "bambu.currentLayer";
    public const string TotalLayers = "bambu.totalLayers";
    public const string JobName = "bambu.jobName";
    public const string Hms = "bambu.hms";
    public const string WifiSignal = "bambu.wifiSignal";
    public const string Model = "bambu.model";
    public const string Firmware = "bambu.firmware";
    public const string NozzleDiameter = "bambu.nozzleDiameter";
    public const string NozzleType = "bambu.nozzleType";
    public const string HumidityIndex = "bambu.humidityIndex";

    public static string TrayMaterial(int slot) => $"bambu.tray{slot}.material";

    public static string TrayColor(int slot) => $"bambu.tray{slot}.color";

    public static string TrayRemaining(int slot) => $"bambu.tray{slot}.remaining";
}

internal static class BambuSpeedProfiles
{
    private static readonly string[] Names = ["silent", "standard", "sport", "ludicrous"];

    public static IReadOnlyList<string> All => Names;

    public static string? Name(int? level) => level is >= 1 and <= 4 ? Names[level.Value - 1] : null;

    public static int? Level(string name)
    {
        var index = Array.IndexOf(Names, name);
        return index < 0 ? null : index + 1;
    }
}
