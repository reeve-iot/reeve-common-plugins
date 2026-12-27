using System.Globalization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.BambuLab.Protocol;

namespace Reeve.Plugins.BambuLab.Canonical;

internal static class BambuProjection
{
    private const string Number = "number";
    private const string Text = "string";

    private static readonly ValueList<string> PrintStatuses =
        new(["idle", "init", "prepare", "slicing", "running", "pause", "finish", "failed"]);

    private static readonly ValueList<string> OperationalStates = new(
    [
        ApplianceOperationalStateTokens.Stopped, ApplianceOperationalStateTokens.Running, ApplianceOperationalStateTokens.Paused,
    ]);

    private static readonly ValueList<string> Commands = new(
        [ApplianceCommandTokens.Pause, ApplianceCommandTokens.Resume, ApplianceCommandTokens.Stop]);

    public static IReadOnlyList<TypedDiscoveredDevice> Describe(BambuLabConfig config, PrinterSnapshot snapshot)
    {
        var serial = config.Serial;
        var controllable = !snapshot.SignatureRequired;
        var devices = new List<TypedDiscoveredDevice> { DescribePrinter(config, snapshot, controllable) };

        if (snapshot.ChamberLight is not null)
        {
            devices.Add(new DiscoveredLightDevice(
                BambuDevices.ChamberLight(serial), $"{config.Name} chamber light", SourceTopic: null,
                new DiscoveredToggleFeature(BambuKeys.LightIsOn, "Light", controllable)));
        }

        foreach (var fan in snapshot.Fans)
        {
            devices.Add(new DiscoveredFanDevice(
                BambuDevices.Fan(serial, fan.Fan), $"{config.Name} {BambuDevices.FanName(fan.Fan)}", SourceTopic: null,
                new DiscoveredToggleFeature(BambuKeys.FanIsOn, "Fan", controllable),
                SpeedPercent: new DiscoveredNumericFeature(BambuKeys.FanPercent, "Speed", controllable, 0, 100, 10, "%")));
        }

        foreach (var ams in snapshot.Ams)
        {
            devices.Add(DescribeAms(config, ams));
        }

        if (snapshot.CameraUrl is not null)
        {
            devices.Add(new DiscoveredCameraDevice(BambuDevices.Camera(serial), $"{config.Name} camera", SourceTopic: null));
        }

        return devices;
    }

    public static IReadOnlyList<CanonicalDevice> Map(BambuLabConfig config, PrinterSnapshot snapshot, DateTimeOffset now)
    {
        var serial = config.Serial;
        var devices = new List<CanonicalDevice> { MapPrinter(config, snapshot, now) };

        if (snapshot.ChamberLight is { } lightOn)
        {
            var id = BambuDevices.ChamberLight(serial);
            devices.Add(new LightDevice(BambuDevices.IdFor(id), id, $"{config.Name} chamber light", true, now, lightOn));
        }

        foreach (var fan in snapshot.Fans)
        {
            var id = BambuDevices.Fan(serial, fan.Fan);
            devices.Add(new FanDevice(BambuDevices.IdFor(id), id, $"{config.Name} {BambuDevices.FanName(fan.Fan)}", true, now,
                IsOn: fan.Percent > 0, Percent: fan.Percent));
        }

        foreach (var ams in snapshot.Ams)
        {
            devices.Add(MapAms(config, ams, now));
        }

        if (snapshot.CameraUrl is not null)
        {
            var id = BambuDevices.Camera(serial);
            devices.Add(new CameraDevice(BambuDevices.IdFor(id), id, $"{config.Name} camera", true, now));
        }

        return devices;
    }

    private static DiscoveredApplianceDevice DescribePrinter(BambuLabConfig config, PrinterSnapshot snapshot, bool controllable)
    {
        var unmapped = new List<DiscoveredUnmappedProperty>
        {
            new(BambuKeys.PrintStatus, "Print status", IsControllable: false, "enum", AllowedValues: PrintStatuses),
            new(BambuKeys.Progress, "Progress", IsControllable: false, Number, Unit: "%"),
            new(BambuKeys.CurrentLayer, "Current layer", IsControllable: false, Number),
            new(BambuKeys.TotalLayers, "Total layers", IsControllable: false, Number),
            new(BambuKeys.JobName, "Job name", IsControllable: false, Text),
            new(BambuKeys.Hms, "Health messages", IsControllable: false, Text),
            new(BambuKeys.WifiSignal, "Wi-Fi signal", IsControllable: false, Number, Unit: "dBm"),
            new(BambuKeys.Model, "Model", IsControllable: false, Text),
            new(BambuKeys.Firmware, "Firmware", IsControllable: false, Text),
        };
        if (snapshot.NozzleDiameter is not null)
        {
            unmapped.Add(new(BambuKeys.NozzleDiameter, "Nozzle diameter", IsControllable: false, Number, Unit: "mm"));
        }

        if (snapshot.NozzleType is not null)
        {
            unmapped.Add(new(BambuKeys.NozzleType, "Nozzle type", IsControllable: false, Text));
        }

        var id = BambuDevices.Printer(config.Serial);
        return new DiscoveredApplianceDevice(
            id, config.Name, SourceTopic: null,
            OperationalState: new DiscoveredEnumFeature(BambuKeys.OperationalState, "State", IsControllable: false, OperationalStates),
            Command: controllable ? new DiscoveredEnumFeature(BambuKeys.Command, "Command", IsControllable: true, Commands) : null,
            Mode: snapshot.SpeedLevel is null
                ? null
                : new DiscoveredEnumFeature(BambuKeys.Mode, "Speed", controllable, new ValueList<string>(BambuSpeedProfiles.All)),
            Phase: new DiscoveredTextFeature(BambuKeys.Phase, "Stage", IsControllable: false),
            RemainingTime: new DiscoveredNumericFeature(BambuKeys.RemainingTime, "Remaining time", IsControllable: false, Unit: "s"),
            Error: new DiscoveredTextFeature(BambuKeys.Error, "Error", IsControllable: false),
            UnmappedProperties: new ValueList<DiscoveredUnmappedProperty>(unmapped))
        {
            Channels = new ValueList<DiscoveredApplianceChannel>(snapshot.Zones.Select(zone => DescribeZone(zone, controllable))),
        };
    }

    private static DiscoveredApplianceChannel DescribeZone(TemperatureZone zone, bool controllable)
    {
        var members = new List<DiscoveredChannelMember>
        {
            new(BambuKeys.CurrentTemperature,
                CanonicalPropertyKey.Format(BambuKeys.ChannelPath, zone.Channel, BambuKeys.CurrentTemperature),
                "Temperature", IsControllable: false),
        };
        if (zone.Target is not null)
        {
            var writable = controllable && zone.SetGcode is not null;
            members.Add(new(BambuKeys.TargetTemperature,
                CanonicalPropertyKey.Format(BambuKeys.ChannelPath, zone.Channel, BambuKeys.TargetTemperature),
                "Target temperature", writable,
                MinValue: writable ? 0 : null, MaxValue: writable ? zone.Maximum : null, Step: writable ? 1 : null));
        }

        return new DiscoveredApplianceChannel(zone.Channel, zone.Label) { Members = new ValueList<DiscoveredChannelMember>(members) };
    }

    private static ApplianceDevice MapPrinter(BambuLabConfig config, PrinterSnapshot snapshot, DateTimeOffset now)
    {
        var unmapped = new List<CanonicalUnmappedProperty>
        {
            new(BambuKeys.PrintStatus, UnmappedPropertyValueType.Enum, snapshot.PrintStatus, "Print status", PrintStatuses),
            Numeric(BambuKeys.Progress, snapshot.Progress, "Progress", "%"),
            Numeric(BambuKeys.CurrentLayer, snapshot.CurrentLayer, "Current layer"),
            Numeric(BambuKeys.TotalLayers, snapshot.TotalLayers, "Total layers"),
            Textual(BambuKeys.JobName, snapshot.JobName, "Job name"),
            Textual(BambuKeys.Hms, snapshot.Hms.Count == 0 ? null : string.Join(",", snapshot.Hms), "Health messages"),
            Numeric(BambuKeys.WifiSignal, snapshot.WifiSignal, "Wi-Fi signal", "dBm"),
            Textual(BambuKeys.Model, snapshot.Model, "Model"),
            Textual(BambuKeys.Firmware, snapshot.Firmware, "Firmware"),
        };
        if (snapshot.NozzleDiameter is { } diameter)
        {
            unmapped.Add(Numeric(BambuKeys.NozzleDiameter, diameter, "Nozzle diameter", "mm"));
        }

        if (snapshot.NozzleType is { } nozzleType)
        {
            unmapped.Add(Textual(BambuKeys.NozzleType, nozzleType, "Nozzle type"));
        }

        var id = BambuDevices.Printer(config.Serial);
        return new ApplianceDevice(
            BambuDevices.IdFor(id), id, config.Name, true, now,
            OperationalState: OperationalState(snapshot.PrintStatus),
            Mode: BambuSpeedProfiles.Name(snapshot.SpeedLevel),
            Phase: snapshot.Stage,
            RemainingTime: snapshot.RemainingMinutes is { } minutes ? (int)Math.Min(minutes * 60L, 259200) : null,
            Error: snapshot.PrintError,
            UnmappedProperties: new ValueList<CanonicalUnmappedProperty>(unmapped))
        {
            Channels = new ValueList<ApplianceChannel>(snapshot.Zones.Select(zone =>
                new ApplianceChannel(zone.Channel, zone.Label) { CurrentTemperature = zone.Current, TargetTemperature = zone.Target })),
        };
    }

    internal static string? OperationalState(string? printStatus) => printStatus switch
    {
        "running" or "prepare" or "slicing" or "init" => ApplianceOperationalStateTokens.Running,
        "pause" => ApplianceOperationalStateTokens.Paused,
        "idle" or "finish" or "failed" => ApplianceOperationalStateTokens.Stopped,
        _ => null,
    };

    private static DiscoveredSensorDevice DescribeAms(BambuLabConfig config, AmsReading ams)
    {
        var unmapped = new List<DiscoveredUnmappedProperty>();
        if (ams.HumidityIndex is not null)
        {
            unmapped.Add(new(BambuKeys.HumidityIndex, "Humidity index", IsControllable: false, Number));
        }

        foreach (var tray in ams.Trays)
        {
            unmapped.Add(new(BambuKeys.TrayMaterial(tray.Slot), $"Slot {tray.Slot} material", IsControllable: false, Text));
            unmapped.Add(new(BambuKeys.TrayColor(tray.Slot), $"Slot {tray.Slot} colour", IsControllable: false, Text));
            unmapped.Add(new(BambuKeys.TrayRemaining(tray.Slot), $"Slot {tray.Slot} remaining", IsControllable: false, Number, Unit: "%"));
        }

        return new DiscoveredSensorDevice(
            BambuDevices.Ams(config.Serial, ams.Id), $"{config.Name} {BambuDevices.AmsName(ams.Id)}", SourceTopic: null,
            Temperature: ams.Temperature is null
                ? null
                : new DiscoveredNumericFeature(BambuKeys.SensorTemperature, "Temperature", IsControllable: false),
            Humidity: ams.Humidity is null
                ? null
                : new DiscoveredNumericFeature(BambuKeys.SensorHumidity, "Humidity", IsControllable: false),
            UnmappedProperties: new ValueList<DiscoveredUnmappedProperty>(unmapped));
    }

    private static SensorDevice MapAms(BambuLabConfig config, AmsReading ams, DateTimeOffset now)
    {
        var unmapped = new List<CanonicalUnmappedProperty>();
        if (ams.HumidityIndex is { } index)
        {
            unmapped.Add(Numeric(BambuKeys.HumidityIndex, index, "Humidity index"));
        }

        foreach (var tray in ams.Trays)
        {
            unmapped.Add(Textual(BambuKeys.TrayMaterial(tray.Slot), tray.Material, $"Slot {tray.Slot} material"));
            unmapped.Add(Textual(BambuKeys.TrayColor(tray.Slot), tray.Color, $"Slot {tray.Slot} colour"));
            unmapped.Add(Numeric(BambuKeys.TrayRemaining(tray.Slot), tray.RemainingPercent, $"Slot {tray.Slot} remaining", "%"));
        }

        var id = BambuDevices.Ams(config.Serial, ams.Id);
        return new SensorDevice(
            BambuDevices.IdFor(id), id, $"{config.Name} {BambuDevices.AmsName(ams.Id)}", true, now,
            Temperature: ams.Temperature,
            Humidity: ams.Humidity,
            UnmappedProperties: new ValueList<CanonicalUnmappedProperty>(unmapped));
    }

    private static CanonicalUnmappedProperty Numeric(string key, double? value, string name, string? unit = null) =>
        new(key, UnmappedPropertyValueType.Number, value?.ToString(CultureInfo.InvariantCulture), name, Unit: unit);

    private static CanonicalUnmappedProperty Textual(string key, string? value, string name) =>
        new(key, UnmappedPropertyValueType.String, value, name);
}
