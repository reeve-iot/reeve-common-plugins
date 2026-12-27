using System.Buffers;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.BambuLab.Protocol;

internal enum BambuFan
{
    PartCooling,
    Auxiliary,
    Chamber,
}

internal sealed record TemperatureZone(int Channel, string Label, double Current, double? Target, string? SetGcode, int Maximum);

internal sealed record FanReading(BambuFan Fan, int Percent);

internal sealed record TrayReading(int Slot, string? Material, string? Color, int? RemainingPercent);

internal sealed record AmsReading(int Id, string? RackModel, double? Humidity, int? HumidityIndex, double? Temperature, ValueList<TrayReading> Trays);

internal sealed record PrinterSnapshot(
    bool Ready,
    string? Model,
    string? Firmware,
    string? PrintStatus,
    string? Stage,
    int? Progress,
    int? RemainingMinutes,
    int? CurrentLayer,
    int? TotalLayers,
    string? JobName,
    int? SpeedLevel,
    string? PrintError,
    ValueList<string> Hms,
    int? WifiSignal,
    double? NozzleDiameter,
    string? NozzleType,
    bool SignatureRequired,
    ValueList<TemperatureZone> Zones,
    bool? ChamberLight,
    bool HasSecondChamberLight,
    ValueList<FanReading> Fans,
    ValueList<AmsReading> Ams,
    Uri? CameraUrl);

internal static class BambuReportReader
{
    public const int NozzleChannel = 0;
    public const int BedChannel = 1;
    public const int ChamberChannel = 2;
    public const int LeftNozzleChannel = 3;

    private const string NoColor = "00000000";
    private const int IdleStage = 255;
    private const long SignatureRequiredFlag = 0x20000000;
    private const int AuthorizationControlFlag = 0x10;
    private const int DriestHumidityLevel = 1;
    private const int WettestHumidityLevel = 5;

    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789ABCDEFabcdef");

    private static readonly HashSet<string> PrintStatuses = new(StringComparer.Ordinal)
    {
        "failed", "finish", "idle", "init", "pause", "prepare", "running", "slicing",
    };

    public static PrinterSnapshot Read(JsonObject print, JsonArray? modules)
    {
        ArgumentNullException.ThrowIfNull(print);

        var model = BambuModels.Detect(modules);
        var gcodeState = BambuJson.Text(print["gcode_state"]);
        var status = gcodeState?.ToLowerInvariant() is { } lowered && PrintStatuses.Contains(lowered) ? lowered : null;
        var (chamberLight, secondLight) = ReadLights(print);
        var (nozzleDiameter, nozzleType) = ReadMountedNozzle(print);

        return new PrinterSnapshot(
            Ready: gcodeState is not null,
            Model: model,
            Firmware: BambuModels.Firmware(modules),
            PrintStatus: status,
            Stage: BambuStages.Name(ReadStage(print, gcodeState)),
            Progress: status is "prepare" or "slicing" ? 0 : BambuJson.IntegerIn(print["mc_percent"], 0, 100),
            RemainingMinutes: BambuJson.IntegerIn(print["mc_remaining_time"], 0, int.MaxValue),
            CurrentLayer: BambuJson.IntegerIn(print["layer_num"], 0, int.MaxValue),
            TotalLayers: BambuJson.IntegerIn(print["total_layer_num"], 0, int.MaxValue),
            JobName: BambuJson.NonEmptyText(print["subtask_name"]),
            SpeedLevel: BambuJson.IntegerIn(print["spd_lvl"], 1, 4),
            PrintError: ReadPrintError(print),
            Hms: new ValueList<string>(ReadHms(print)),
            WifiSignal: ReadWifiSignal(print),
            NozzleDiameter: nozzleDiameter,
            NozzleType: nozzleType,
            SignatureRequired: ReadSignatureRequired(print),
            Zones: new ValueList<TemperatureZone>(ReadZones(print, model)),
            ChamberLight: chamberLight,
            HasSecondChamberLight: secondLight,
            Fans: new ValueList<FanReading>(ReadFans(print, model)),
            Ams: new ValueList<AmsReading>(ReadAms(print)),
            CameraUrl: ReadCameraUrl(print));
    }

    private static JsonNode? DeviceBlock(JsonObject print, string part, string member) =>
        BambuJson.Child(print["device"], part, member);

    private static int? ReadStage(JsonObject print, string? gcodeState)
    {
        var stage = BambuJson.Integer(print["stg_cur"]) ?? BambuJson.Integer(BambuJson.Child(print, "stage", "_id"));
        if (gcodeState == "FAILED")
        {
            return IdleStage;
        }

        var reportsIdle = BambuJson.Text(print["print_type"]) == "idle";
        return stage == 0 && reportsIdle && gcodeState != "RUNNING" ? IdleStage : stage;
    }

    private static string? ReadPrintError(JsonObject print)
    {
        if (BambuJson.Integer(print["print_error"]) is not { } code || code == 0)
        {
            return null;
        }

        var hex = code.ToString("X8", CultureInfo.InvariantCulture);
        return $"{hex[..4]}_{hex[4..]}";
    }

    private static List<string> ReadHms(JsonObject print)
    {
        var codes = new List<string>();
        foreach (var entry in BambuJson.Objects(print["hms"]))
        {
            if (BambuJson.Integer(entry["attr"]) is { } attr && BambuJson.Integer(entry["code"]) is { } code)
            {
                var a = attr.ToString("X8", CultureInfo.InvariantCulture);
                var c = code.ToString("X8", CultureInfo.InvariantCulture);
                codes.Add($"HMS_{a[..4]}_{a[4..]}_{c[..4]}_{c[4..]}");
            }
        }

        return codes;
    }

    private static int? ReadWifiSignal(JsonObject print)
    {
        var text = BambuJson.Text(print["wifi_signal"]);
        return text is not null
               && int.TryParse(text.Replace("dBm", string.Empty, StringComparison.Ordinal), NumberStyles.AllowLeadingSign,
                   CultureInfo.InvariantCulture, out var signal)
            ? signal
            : null;
    }

    private static bool ReadSignatureRequired(JsonObject print)
    {
        if (BambuJson.NonEmptyText(print["fun"]) is { } fun)
        {
            return long.TryParse(fun, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var flags)
                   && (flags & SignatureRequiredFlag) != 0;
        }

        return BambuJson.Integer(print["flag3"]) is { } flag3 && (flag3 & AuthorizationControlFlag) != 0;
    }

    private static (double? Diameter, string? Type) ReadMountedNozzle(JsonObject print)
    {
        if (DeviceBlock(print, "nozzle", "info") is not JsonArray nozzles)
        {
            return (BambuJson.Number(print["nozzle_diameter"]), BambuJson.NonEmptyText(print["nozzle_type"]));
        }

        var mounted = BambuJson.Objects(nozzles).FirstOrDefault(n => BambuJson.Integer(n["id"]) == 0);
        return (BambuJson.Number(mounted?["diameter"]), NozzleTypeName(BambuJson.Text(mounted?["type"])));
    }

    private static string? NozzleTypeName(string? code)
    {
        if (code is not { Length: >= 4 })
        {
            return null;
        }

        if (code[1] == 'U')
        {
            return "tpu_high_flow";
        }

        var material = code[2..4] switch
        {
            "00" => "stainless_steel",
            "01" => "hardened_steel",
            "05" => "tungsten_carbide",
            _ => null,
        };
        return material is not null && code[1] is 'H' or 'E' ? $"high_flow_{material}" : material;
    }

    private static List<TemperatureZone> ReadZones(JsonObject print, string? model)
    {
        var zones = ReadNozzles(print);
        if (ReadBed(print) is { } bed)
        {
            zones.Add(bed);
        }

        if (ReadChamber(print, model) is { } chamber)
        {
            zones.Add(chamber);
        }

        return zones;
    }

    private static List<TemperatureZone> ReadNozzles(JsonObject print)
    {
        var zones = new List<TemperatureZone>();
        var extruders = BambuJson.Objects(DeviceBlock(print, "extruder", "info"))
            .Select(e => (Id: BambuJson.Integer(e["id"]), Packed: BambuJson.Integer(e["temp"])))
            .Where(e => e.Id is 0 or 1 && e.Packed is not null)
            .ToList();
        var dual = extruders.Count > 1;
        foreach (var (id, packed) in extruders)
        {
            var (current, target) = Unpack(packed!.Value);
            zones.Add(id == 0
                ? new TemperatureZone(NozzleChannel, dual ? "Right nozzle" : "Nozzle", current, target, dual ? null : "M104", 300)
                : new TemperatureZone(LeftNozzleChannel, "Left nozzle", current, target, null, 300));
        }

        if (extruders.Count == 0 && BambuJson.Number(print["nozzle_temper"]) is { } nozzle)
        {
            zones.Add(new TemperatureZone(NozzleChannel, "Nozzle", Math.Round(nozzle),
                Rounded(BambuJson.Number(print["nozzle_target_temper"])), "M104", 300));
        }

        return zones;
    }

    private static TemperatureZone? ReadBed(JsonObject print)
    {
        if (BambuJson.Integer(BambuJson.Child(DeviceBlock(print, "bed", "info"), "temp")) is { } packed)
        {
            var (current, target) = Unpack(packed);
            return new TemperatureZone(BedChannel, "Bed", current, target, "M140", 120);
        }

        if (BambuJson.Number(print["bed_temper"]) is not { } bed)
        {
            return null;
        }

        var legacyTarget = BambuJson.Number(print["bed_target_temper"]);
        return new TemperatureZone(BedChannel, "Bed", Math.Round(bed),
            legacyTarget is null ? null : Math.Floor(legacyTarget.Value), "M140", 120);
    }

    private static TemperatureZone? ReadChamber(JsonObject print, string? model)
    {
        if (BambuJson.Integer(BambuJson.Child(DeviceBlock(print, "ctc", "info"), "temp")) is { } packed)
        {
            var (current, target) = Unpack(packed);
            return new TemperatureZone(ChamberChannel, "Chamber", current, target, null, 0);
        }

        return BambuModels.HasLegacyChamberSensor(model) && BambuJson.Number(print["chamber_temper"]) is { } chamber
            ? new TemperatureZone(ChamberChannel, "Chamber", Math.Round(chamber), null, null, 0)
            : null;
    }

    private static (double Current, double Target) Unpack(int packed) => (packed & 0xFFFF, (packed >> 16) & 0xFFFF);

    private static double? Rounded(double? value) => value is null ? null : Math.Round(value.Value);

    private static (bool? ChamberLight, bool HasSecond) ReadLights(JsonObject print)
    {
        var modes = BambuJson.Objects(print["lights_report"])
            .Select(l => (Node: BambuJson.Text(l["node"]), Mode: BambuJson.Text(l["mode"])))
            .ToList();
        var first = modes.FirstOrDefault(m => m.Node == "chamber_light");
        var second = modes.FirstOrDefault(m => m.Node == "chamber_light2");
        if (first.Node is null)
        {
            return (null, false);
        }

        return (first.Mode == "on" || second.Mode == "on", second.Node is not null);
    }

    private static List<FanReading> ReadFans(JsonObject print, string? model)
    {
        var parts = BambuJson.Objects(DeviceBlock(print, "airduct", "parts"))
            .Select(p => (Id: BambuJson.Integer(p["id"]), State: BambuJson.Integer(p["state"])))
            .Where(p => p.Id is not null)
            .ToDictionary(p => p.Id!.Value, p => p.State);

        var fans = new List<FanReading>();
        Add(BambuFan.PartCooling, 16, "cooling_fan_speed");
        if (BambuModels.HasAuxiliaryFans(model))
        {
            Add(BambuFan.Auxiliary, 32, "big_fan1_speed");
            Add(BambuFan.Chamber, 48, "big_fan2_speed");
        }

        return fans;

        void Add(BambuFan fan, int part, string legacyKey)
        {
            int? percent = parts.TryGetValue(part, out var state)
                ? state is >= 0 and <= 100 ? state : null
                : BambuJson.IntegerIn(print[legacyKey], 0, 15) is { } raw ? LegacyFanPercent(raw) : null;
            if (percent is not null)
            {
                fans.Add(new FanReading(fan, percent.Value));
            }
        }
    }

    internal static int LegacyFanPercent(int raw) => (int)Math.Ceiling(raw / 15.0 * 10.0) * 10;

    private static List<AmsReading> ReadAms(JsonObject print)
    {
        var units = new List<AmsReading>();
        foreach (var unit in BambuJson.Objects(BambuJson.Child(print, "ams", "ams")))
        {
            if (BambuJson.IntegerIn(unit["id"], 0, int.MaxValue) is not { } id)
            {
                continue;
            }

            var trays = BambuJson.Objects(unit["tray"])
                .Select(ReadTray)
                .OfType<TrayReading>()
                .OrderBy(t => t.Slot);
            var temperature = BambuJson.Number(unit["temp"]);
            units.Add(new AmsReading(
                id,
                RackModel(BambuJson.Text(unit["info"])),
                BambuJson.IntegerIn(unit["humidity_raw"], 1, 100),
                ReadHumidityLevel(unit["humidity"]),
                temperature is > 0 and <= 100 ? temperature : null,
                new ValueList<TrayReading>(trays)));
        }

        units.Sort((a, b) => a.Id.CompareTo(b.Id));
        return units;
    }

    private static string? RackModel(string? info) =>
        long.TryParse(info, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var bits)
            ? (bits & 0xF) switch
            {
                6 => "AMS 3H",
                7 => "AMS 3P",
                _ => null,
            }
            : null;

    private static int? ReadHumidityLevel(JsonNode? raw) =>
        BambuJson.IntegerIn(raw, DriestHumidityLevel, WettestHumidityLevel) is { } level
            ? DriestHumidityLevel + WettestHumidityLevel - level
            : null;

    private static TrayReading? ReadTray(JsonObject tray)
    {
        if (BambuJson.IntegerIn(tray["id"], 0, int.MaxValue) is not { } id)
        {
            return null;
        }

        if (!BambuTrays.HoldsSpool(tray))
        {
            return new TrayReading(id + 1, null, null, null);
        }

        var color = BambuJson.Text(tray["tray_color"]);
        return new TrayReading(
            id + 1,
            BambuTrays.Material(tray),
            color is { Length: >= 6 } and not NoColor && color.AsSpan(0, 6).IndexOfAnyExcept(HexDigits) < 0
                ? "#" + color[..6].ToUpperInvariant()
                : null,
            BambuJson.IntegerIn(tray["remain"], 0, 100));
    }

    private static Uri? ReadCameraUrl(JsonObject print) =>
        BambuJson.Text(BambuJson.Child(print, "ipcam", "rtsp_url")) is { } text
        && Uri.TryCreate(text, UriKind.Absolute, out var url)
        && url.Scheme is "rtsp" or "rtsps"
        && url.Host.Length > 0
            ? url
            : null;
}
