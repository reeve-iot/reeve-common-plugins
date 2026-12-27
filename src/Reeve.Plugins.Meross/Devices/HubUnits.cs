using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Meross.Protocol;

namespace Reeve.Plugins.Meross.Devices;

internal static class HubSubdevice
{
    private const int OnlineStatus = 1;

    public static IEnumerable<System.Text.Json.Nodes.JsonObject> List(MerossSnapshot snapshot) =>
        MerossJson.Items(snapshot.Digest.Child("hub")?["subdevice"]);

    public static bool IsOnline(MerossSnapshot snapshot, string subdeviceId) =>
        MerossJson.ById(List(snapshot), subdeviceId).Integer("status") == OnlineStatus;

    public static double? Battery(MerossSnapshot snapshot, string subdeviceId) =>
        MerossJson.ById(snapshot.Entries(MerossNamespaces.HubBattery, "battery"), subdeviceId).Number("value") is >= 0 and <= 100 and var level
            ? level
            : null;

    public static System.Text.Json.Nodes.JsonObject? Sensor(MerossSnapshot snapshot, string subdeviceId) =>
        MerossJson.ById(snapshot.Entries(MerossNamespaces.HubSensorAll, "all"), subdeviceId);

    public static DiscoveredNumericFeature BatteryFeature =>
        new("battery", "Battery", IsControllable: false, 0, 100, 1, "%");
}

internal abstract class ReadOnlyUnit(string sourceId, string friendlyName) : MerossUnit(sourceId, friendlyName)
{
    public override IReadOnlyList<MerossRequest> Translate(DeviceCommand command, MerossSnapshot snapshot) =>
        throw new NotSupportedException($"{FriendlyName} is read-only and accepts no command.");
}

internal sealed class HubUnit(string sourceId, string friendlyName, MerossIdentity identity)
    : ReadOnlyUnit(sourceId, friendlyName)
{
    public override string Signature => "hub";

    public override TypedDiscoveredDevice Describe() =>
        new DiscoveredCoordinatorDevice(
            SourceId, FriendlyName, null,
            FirmwareVersion: new DiscoveredTextFeature("firmwareVersion", "Firmware Version", false),
            NetworkAddress: new DiscoveredTextFeature("networkAddress", "Network Address", false));

    public override CanonicalDevice Read(MerossSnapshot snapshot, DateTimeOffset observedAt) =>
        new CoordinatorDevice(Id, SourceId, FriendlyName, true, observedAt,
            FirmwareVersion: identity.FirmwareVersion,
            NetworkAddress: identity.InnerIp,
            PairedDeviceCount: HubSubdevice.List(snapshot).Count());
}

internal sealed class HubTemperatureHumidityUnit(string sourceId, string friendlyName, string subdeviceId)
    : ReadOnlyUnit(sourceId, friendlyName)
{
    public override string Signature => $"temphum:{subdeviceId}";

    public override TypedDiscoveredDevice Describe() =>
        new DiscoveredSensorDevice(
            SourceId, FriendlyName, null,
            Temperature: new DiscoveredNumericFeature("temperature", "Temperature", false, Unit: "°C"),
            Humidity: new DiscoveredNumericFeature("humidity", "Humidity", false, 0, 100, Unit: "%"),
            BatteryLevel: HubSubdevice.BatteryFeature);

    public override CanonicalDevice? Read(MerossSnapshot snapshot, DateTimeOffset observedAt)
    {
        var entry = HubSubdevice.Sensor(snapshot, subdeviceId);
        if (entry is null)
        {
            return null;
        }

        return new SensorDevice(Id, SourceId, FriendlyName, HubSubdevice.IsOnline(snapshot, subdeviceId), observedAt,
            Temperature: MerossCanonicalMaps.Temperature(entry.Child("temperature").Number("latest")),
            Humidity: entry.Child("humidity").Number("latest") / 10d is >= 0 and <= 100 and var humidity ? humidity : null,
            BatteryLevel: HubSubdevice.Battery(snapshot, subdeviceId));
    }
}

internal sealed class HubContactUnit(string sourceId, string friendlyName, string subdeviceId)
    : ReadOnlyUnit(sourceId, friendlyName)
{
    public override string Signature => $"contact:{subdeviceId}";

    public override TypedDiscoveredDevice Describe() =>
        new DiscoveredSensorDevice(
            SourceId, FriendlyName, null,
            ContactOpen: new DiscoveredToggleFeature("contactOpen", "Contact", false),
            BatteryLevel: HubSubdevice.BatteryFeature);

    public override CanonicalDevice? Read(MerossSnapshot snapshot, DateTimeOffset observedAt)
    {
        if (HubSubdevice.Sensor(snapshot, subdeviceId).Child("doorWindow").Integer("status") is not { } status)
        {
            return null;
        }

        return new SensorDevice(Id, SourceId, FriendlyName, HubSubdevice.IsOnline(snapshot, subdeviceId), observedAt,
            ContactOpen: status != 0,
            BatteryLevel: HubSubdevice.Battery(snapshot, subdeviceId));
    }
}

internal sealed class HubSmokeUnit(string sourceId, string friendlyName, string subdeviceId)
    : ReadOnlyUnit(sourceId, friendlyName)
{
    private static readonly string[] AlarmStates =
        [AlarmStateTokens.Normal, AlarmStateTokens.Warning, AlarmStateTokens.Critical];

    public override string Signature => $"smoke:{subdeviceId}";

    public override TypedDiscoveredDevice Describe() =>
        new DiscoveredSmokeCoDetectorDevice(
            SourceId, FriendlyName, null,
            Smoke: new DiscoveredToggleFeature("smoke", "Smoke", false),
            TestMode: new DiscoveredToggleFeature("testMode", "Test", false),
            BatteryLevel: HubSubdevice.BatteryFeature,
            FaultDetected: new DiscoveredToggleFeature("fault", "Fault", false),
            Muted: new DiscoveredToggleFeature("muted", "Muted", false),
            AlarmState: new DiscoveredEnumFeature("alarmState", "Alarm State", false, AlarmStates));

    public override CanonicalDevice? Read(MerossSnapshot snapshot, DateTimeOffset observedAt)
    {
        var alarm = HubSubdevice.Sensor(snapshot, subdeviceId).Child("smokeAlarm");
        if (alarm is null)
        {
            return null;
        }

        var reading = MerossCanonicalMaps.Smoke(alarm.Integer("status"));

        return new SmokeCoDetectorDevice(Id, SourceId, FriendlyName, HubSubdevice.IsOnline(snapshot, subdeviceId), observedAt,
            SmokeDetected: reading?.Smoke,
            TestMode: reading?.Test,
            BatteryLevel: HubSubdevice.Battery(snapshot, subdeviceId),
            FaultDetected: reading?.Fault,
            Muted: reading?.Muted,
            AlarmState: reading?.AlarmState);
    }
}
