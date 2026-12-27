using System.Text.Json.Nodes;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.UniFiProtect.Protocol;

namespace Reeve.Plugins.UniFiProtect;

internal readonly record struct CameraFeatures(
    bool Hdr, bool Microphone, bool StatusLight, bool SmartObjects, bool SmartSounds, bool Doorbell)
{
    public static CameraFeatures Of(JsonObject camera)
    {
        var flags = camera.Child("featureFlags");
        return new CameraFeatures(
            Hdr: flags?.Flag("hasHdr") is true,
            Microphone: flags?.Flag("hasMic") is true,
            StatusLight: flags?.Flag("hasLedStatus") is true,
            SmartObjects: flags?.Texts("smartDetectTypes").Count > 0,
            SmartSounds: flags?.Texts("smartDetectAudioTypes").Count > 0,
            Doorbell: camera.Text("type")?.Contains("doorbell", StringComparison.OrdinalIgnoreCase) is true);
    }
}

internal readonly record struct SensorFeatures(
    bool Temperature, bool Humidity, bool Illuminance, bool Motion, bool Contact, bool Leak, bool Tamper, bool Battery)
{
    public bool Any => Temperature || Humidity || Illuminance || Motion || Contact || Leak || Tamper || Battery;

    public static SensorFeatures Of(JsonObject sensor)
    {
        var flags = sensor.Child("featureFlags");
        var mount = sensor.Text("mountType");
        var onLeakMount = mount == "leak";
        return new SensorFeatures(
            Temperature: Supports(flags, "temperature") && !onLeakMount && Enabled(sensor, "temperatureSettings"),
            Humidity: Supports(flags, "humidity") && !onLeakMount && Enabled(sensor, "humiditySettings"),
            Illuminance: Supports(flags, "light") && !onLeakMount && Enabled(sensor, "lightSettings"),
            Motion: Supports(flags, "motion") && !onLeakMount && Enabled(sensor, "motionSettings"),
            Contact: Supports(flags, "open") && mount is "door" or "window" or "garage",
            Leak: Supports(flags, "waterLeak") && (onLeakMount || LeakChannelEnabled(sensor)),
            Tamper: Supports(flags, "tamper"),
            Battery: BatteryOf(sensor) is not null);
    }

    public static JsonObject? BatteryOf(JsonObject sensor)
        => sensor.Child("wirelessConnectionState")?.Child("batteryStatus") ?? sensor.Child("batteryStatus");

    private static bool Supports(JsonObject? flags, string capability)
        => flags?.Child(capability)?.Number("channelCount") > 0;

    private static bool Enabled(JsonObject sensor, string settings)
        => sensor.Child(settings)?.Flag("isEnabled") is true;

    private static bool LeakChannelEnabled(JsonObject sensor)
        => sensor.Child("leakSettings") is { } leak
           && (leak.Flag("isInternalEnabled") is true || leak.Flag("isExternalEnabled") is true);
}

internal static class ProtectProjection
{
    public const string ConnectedState = "CONNECTED";

    public static string Name(ProtectDeviceKind kind, JsonObject device)
        => device.Text("name") is { Length: > 0 } name
            ? name
            : device.Text("type") is { Length: > 0 } model ? model : $"UniFi {kind.Singular()}";

    public static bool Online(JsonObject device)
        => string.Equals(device.Text("state"), ConnectedState, StringComparison.Ordinal);

    public static string DescriptorKey(ProtectDeviceKind kind, JsonObject device) => kind switch
    {
        ProtectDeviceKind.Camera => $"{Name(kind, device)}|{CameraFeatures.Of(device)}",
        ProtectDeviceKind.Sensor => $"{Name(kind, device)}|{SensorFeatures.Of(device)}",
        _ => $"{Name(kind, device)}|{device.Child("lightDeviceSettings")?.IsPresent("ledLevel")}",
    };

    public static TypedDiscoveredDevice Discovered(ProtectDeviceRef device, JsonObject state) => device.Kind switch
    {
        ProtectDeviceKind.Camera => DiscoveredCamera(device, state),
        ProtectDeviceKind.Light => DiscoveredLight(device, state),
        _ => DiscoveredSensor(device, state),
    };

    public static CanonicalDevice Canonical(
        ProtectDeviceRef device, JsonObject state, bool motion, DateTimeOffset observedAt) => device.Kind switch
    {
        ProtectDeviceKind.Camera => CanonicalCamera(device, state, motion, observedAt),
        ProtectDeviceKind.Light => CanonicalLight(device, state, observedAt),
        _ => CanonicalSensor(device, state, observedAt),
    };

    private static DiscoveredCameraDevice DiscoveredCamera(ProtectDeviceRef device, JsonObject camera)
    {
        var features = CameraFeatures.Of(camera);
        return new DiscoveredCameraDevice(
            SourceId: device.SourceId,
            FriendlyName: Name(device.Kind, camera),
            SourceTopic: null,
            Motion: new DiscoveredToggleFeature("camera.motion", "Motion", IsControllable: false),
            HdrMode: features.Hdr
                ? new DiscoveredToggleFeature("camera.hdrMode", "HDR", IsControllable: true)
                : null,
            MicrophoneMuted: features.Microphone
                ? new DiscoveredToggleFeature("camera.microphoneMuted", "Microphone muted", IsControllable: false)
                : null,
            MicrophoneVolume: features.Microphone
                ? new DiscoveredNumericFeature(
                    "camera.microphoneVolume", "Microphone volume", IsControllable: true, MinValue: 1, MaxValue: 100, Step: 1)
                : null,
            StatusLight: features.StatusLight
                ? new DiscoveredToggleFeature("camera.statusLight", "Status light", IsControllable: true)
                : null)
        {
            AvailableEventTypes = CameraEventTypes(features),
        };
    }

    private static List<string> CameraEventTypes(CameraFeatures features)
    {
        var types = new List<string>();
        if (features.SmartObjects)
        {
            types.Add(DeviceEventTypeTokens.CameraObjectDetected);
        }

        if (features.SmartSounds)
        {
            types.Add(DeviceEventTypeTokens.CameraSoundDetected);
        }

        if (features.Doorbell)
        {
            types.Add(DeviceEventTypeTokens.CameraDoorbellPressed);
        }

        return types;
    }

    private static CameraDevice CanonicalCamera(
        ProtectDeviceRef device, JsonObject camera, bool motion, DateTimeOffset observedAt)
    {
        var features = CameraFeatures.Of(camera);
        return new CameraDevice(
            Id: Guid.Empty,
            SourceId: device.SourceId,
            FriendlyName: Name(device.Kind, camera),
            Online: Online(camera),
            LastUpdateUtc: observedAt,
            Motion: motion,
            HdrMode: features.Hdr && camera.Text("hdrType") is { } hdr ? hdr != "off" : null,
            MicrophoneMuted: features.Microphone && camera.Flag("isMicEnabled") is { } enabled ? !enabled : null,
            MicrophoneVolume: features.Microphone && camera.Number("micVolume") is { } volume and >= 0 and <= 100
                ? (int)Math.Round(volume)
                : null,
            StatusLight: features.StatusLight ? camera.Child("ledSettings")?.Flag("isEnabled") : null);
    }

    private static DiscoveredLightDevice DiscoveredLight(ProtectDeviceRef device, JsonObject light)
        => new(
            SourceId: device.SourceId,
            FriendlyName: Name(device.Kind, light),
            SourceTopic: null,
            State: new DiscoveredToggleFeature("light.isOn", "Light", IsControllable: true),
            Brightness: light.Child("lightDeviceSettings")?.IsPresent("ledLevel") is true
                ? new DiscoveredNumericFeature(
                    "light.brightness", "Brightness", IsControllable: true,
                    MinValue: ProtectVocabulary.LedLevelToPercent(ProtectVocabulary.MinLedLevel),
                    MaxValue: ProtectVocabulary.LedLevelToPercent(ProtectVocabulary.MaxLedLevel))
                : null);

    private static LightDevice CanonicalLight(ProtectDeviceRef device, JsonObject light, DateTimeOffset observedAt)
        => new(
            Id: Guid.Empty,
            SourceId: device.SourceId,
            FriendlyName: Name(device.Kind, light),
            Online: Online(light),
            LastUpdateUtc: observedAt,
            IsOn: light.Flag("isLightOn") is true,
            Brightness: light.Child("lightDeviceSettings")?.Number("ledLevel") is { } level
                ? ProtectVocabulary.LedLevelToPercent(level)
                : null);

    private static DiscoveredSensorDevice DiscoveredSensor(ProtectDeviceRef device, JsonObject sensor)
    {
        var features = SensorFeatures.Of(sensor);
        return new DiscoveredSensorDevice(
            SourceId: device.SourceId,
            FriendlyName: Name(device.Kind, sensor),
            SourceTopic: null,
            Temperature: Reading(features.Temperature, "sensor.temperature", "Temperature"),
            Humidity: Reading(features.Humidity, "sensor.humidity", "Humidity"),
            Illuminance: Reading(features.Illuminance, "sensor.illuminance", "Illuminance"),
            MotionDetected: Signal(features.Motion, "sensor.motionDetected", "Motion"),
            BatteryLow: Signal(features.Battery, "sensor.batteryLow", "Battery low"),
            BatteryLevel: Reading(features.Battery, "sensor.batteryLevel", "Battery"),
            ContactOpen: Signal(features.Contact, "sensor.contactOpen", "Contact"),
            LeakDetected: Signal(features.Leak, "sensor.leakDetected", "Leak"),
            TamperDetected: Signal(features.Tamper, "sensor.tamperDetected", "Tamper"));
    }

    private static DiscoveredNumericFeature? Reading(bool present, string key, string name)
        => present ? new DiscoveredNumericFeature(key, name, IsControllable: false) : null;

    private static DiscoveredToggleFeature? Signal(bool present, string key, string name)
        => present ? new DiscoveredToggleFeature(key, name, IsControllable: false) : null;

    private static SensorDevice CanonicalSensor(ProtectDeviceRef device, JsonObject sensor, DateTimeOffset observedAt)
    {
        var features = SensorFeatures.Of(sensor);
        var stats = sensor.Child("stats");
        var battery = SensorFeatures.BatteryOf(sensor);
        return new SensorDevice(
            Id: Guid.Empty,
            SourceId: device.SourceId,
            FriendlyName: Name(device.Kind, sensor),
            Online: Online(sensor),
            LastUpdateUtc: observedAt,
            Temperature: features.Temperature ? stats?.Child("temperature")?.Number("value") : null,
            Humidity: features.Humidity && stats?.Child("humidity")?.Number("value") is { } humidity and >= 0 and <= 100
                ? humidity
                : null,
            Illuminance: features.Illuminance ? stats?.Child("light")?.Number("value") : null,
            MotionDetected: features.Motion ? sensor.Flag("isMotionDetected") : null,
            BatteryLevel: battery?.Number("percentage") is { } percentage and >= 0 and <= 100 ? percentage : null,
            BatteryLow: battery?.Flag("isLow"),
            ContactOpen: features.Contact ? sensor.Flag("isOpened") : null,
            LeakDetected: features.Leak
                ? sensor.IsPresent("leakDetectedAt") || sensor.IsPresent("externalLeakDetectedAt")
                : null,
            TamperDetected: features.Tamper ? sensor.IsPresent("tamperingDetectedAt") : null);
    }
}
