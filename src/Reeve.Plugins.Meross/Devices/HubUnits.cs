using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Meross.Protocol;

namespace Reeve.Plugins.Meross.Devices;

internal static class HubSubdevices
{
    private const int OnlineStatus = 1;

    public static IReadOnlyList<JsonObject> List(JsonObject digest) =>
        MerossJson.Items(digest.Child("hub")?[MerossKeys.Subdevice])
            .Where(entry => entry.Text(MerossKeys.Id) is not null)
            .GroupBy(entry => entry.Text(MerossKeys.Id), StringComparer.OrdinalIgnoreCase)
            .Select(entries => entries.FirstOrDefault(IsOnline) ?? entries.First())
            .ToList();

    public static bool IsOnline(JsonObject? entry) => entry.Integer(MerossKeys.Status) == OnlineStatus;
}

internal abstract class HubSubdeviceUnit(string sourceId, string friendlyName, string subdeviceId)
    : MerossUnit(sourceId, friendlyName)
{
    protected static DiscoveredNumericFeature BatteryFeature =>
        new("battery", "Battery", IsControllable: false, 0, 100, 1, "%");

    protected string SubdeviceId { get; } = subdeviceId;

    public override bool IsReachable(MerossSnapshot snapshot) => HubSubdevices.IsOnline(Listed(snapshot));

    protected JsonObject? Listed(MerossSnapshot snapshot) =>
        MerossJson.ById(HubSubdevices.List(snapshot.Digest), SubdeviceId);

    protected JsonObject? Sensor(MerossSnapshot snapshot) =>
        MerossJson.ById(snapshot.Entries(MerossNamespaces.HubSensorAll, MerossKeys.All), SubdeviceId);

    protected double? Battery(MerossSnapshot snapshot) =>
        MerossJson.ById(snapshot.Entries(MerossNamespaces.HubBattery, "battery"), SubdeviceId).Number("value") is >= 0 and <= 100 and var level
            ? level
            : null;
}

internal sealed class HubUnit(string sourceId, string friendlyName, MerossIdentity identity)
    : MerossUnit(sourceId, friendlyName)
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
            PairedDeviceCount: HubSubdevices.List(snapshot.Digest).Count);
}

internal sealed class HubTemperatureHumidityUnit(string sourceId, string friendlyName, string subdeviceId)
    : HubSubdeviceUnit(sourceId, friendlyName, subdeviceId)
{
    public override string Signature => $"temphum:{SubdeviceId}";

    public override TypedDiscoveredDevice Describe() =>
        new DiscoveredSensorDevice(
            SourceId, FriendlyName, null,
            Temperature: new DiscoveredNumericFeature("temperature", "Temperature", false, Unit: "°C"),
            Humidity: new DiscoveredNumericFeature("humidity", "Humidity", false, 0, 100, Unit: "%"),
            BatteryLevel: BatteryFeature);

    public override CanonicalDevice? Read(MerossSnapshot snapshot, DateTimeOffset observedAt)
    {
        var entry = Sensor(snapshot);
        if (entry is null)
        {
            return null;
        }

        return new SensorDevice(Id, SourceId, FriendlyName, true, observedAt,
            Temperature: MerossCanonicalMaps.Temperature(entry.Child(MerossKeys.Temperature).Number(MerossKeys.Latest)),
            Humidity: entry.Child(MerossKeys.Humidity).Number(MerossKeys.Latest) / 10d is >= 0 and <= 100 and var humidity ? humidity : null,
            BatteryLevel: Battery(snapshot));
    }
}

internal sealed class HubContactUnit(string sourceId, string friendlyName, string subdeviceId)
    : HubSubdeviceUnit(sourceId, friendlyName, subdeviceId)
{
    public override string Signature => $"contact:{SubdeviceId}";

    public override TypedDiscoveredDevice Describe() =>
        new DiscoveredSensorDevice(
            SourceId, FriendlyName, null,
            ContactOpen: new DiscoveredToggleFeature("contactOpen", "Contact", false),
            BatteryLevel: BatteryFeature);

    public override CanonicalDevice? Read(MerossSnapshot snapshot, DateTimeOffset observedAt)
    {
        if (Sensor(snapshot).Child("doorWindow").Integer(MerossKeys.Status) is not { } status)
        {
            return null;
        }

        return new SensorDevice(Id, SourceId, FriendlyName, true, observedAt,
            ContactOpen: status != 0,
            BatteryLevel: Battery(snapshot));
    }
}

internal sealed class HubSmokeUnit(string sourceId, string friendlyName, string subdeviceId)
    : HubSubdeviceUnit(sourceId, friendlyName, subdeviceId)
{
    private static readonly string[] AlarmStates =
        [AlarmStateTokens.Normal, AlarmStateTokens.Warning, AlarmStateTokens.Critical];

    public override string Signature => $"smoke:{SubdeviceId}";

    public override TypedDiscoveredDevice Describe() =>
        new DiscoveredSmokeCoDetectorDevice(
            SourceId, FriendlyName, null,
            Smoke: new DiscoveredToggleFeature("smoke", "Smoke", false),
            TestMode: new DiscoveredToggleFeature("testMode", "Test", false),
            BatteryLevel: BatteryFeature,
            FaultDetected: new DiscoveredToggleFeature("fault", "Fault", false),
            Muted: new DiscoveredToggleFeature("muted", "Muted", false),
            AlarmState: new DiscoveredEnumFeature("alarmState", "Alarm State", false, AlarmStates));

    public override CanonicalDevice? Read(MerossSnapshot snapshot, DateTimeOffset observedAt)
    {
        var alarm = Sensor(snapshot).Child("smokeAlarm");
        if (alarm is null)
        {
            return null;
        }

        var reading = MerossCanonicalMaps.Smoke(alarm.Integer(MerossKeys.Status));

        return new SmokeCoDetectorDevice(Id, SourceId, FriendlyName, true, observedAt,
            SmokeDetected: reading?.Smoke,
            TestMode: reading?.Test,
            BatteryLevel: Battery(snapshot),
            FaultDetected: reading?.Fault,
            Muted: reading?.Muted,
            AlarmState: reading?.AlarmState);
    }
}
