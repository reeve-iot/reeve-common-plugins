using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Onvif.Camera;
using Reeve.Plugins.Onvif.Events;
using Reeve.Plugins.Shared.Onvif;

namespace Reeve.Plugins.Onvif;

internal sealed record DeviceReport(
    string SourceId, TypedDiscoveredDevice Description, string DescriptionKey, CanonicalDevice? State, string? StateKey);

internal static class OnvifCanonical
{
    public const string MotionKey = "camera.motion";
    public const string ZoomKey = "camera.zoom";
    public const string PtzPresetKey = "camera.ptzPreset";
    public const string TamperKey = "sensor.tamperDetected";
    public const string ContactKey = "sensor.contactOpen";
    public const string RelayKey = "switch.channels[0].isOn";
    public const string LineCrossed = "lineCrossed";

    private const string FallbackName = "ONVIF camera";

    private static readonly CameraSignal[] Objects =
        [CameraSignal.Person, CameraSignal.Vehicle, CameraSignal.Animal, CameraSignal.Face, CameraSignal.Package];

    public static string CameraId(Guid instance) => $"onvif-{instance}";

    public static string TamperId(Guid instance) => $"{CameraId(instance)}-tamper";

    public static string InputId(Guid instance, string token) => $"{CameraId(instance)}-input-{Uri.EscapeDataString(token)}";

    public static string RelayId(Guid instance, string token) => $"{CameraId(instance)}-relay-{Uri.EscapeDataString(token)}";

    public static CanonicalDevice? Unmet(Guid instance, string id) =>
        id == CameraId(instance)
            ? new CameraDevice(Guid.Empty, id, FallbackName, Online: false, LastUpdateUtc: null)
            : id == TamperId(instance) || id.StartsWith($"{CameraId(instance)}-input-", StringComparison.Ordinal)
                ? new SensorDevice(Guid.Empty, id, FallbackName, Online: false, LastUpdateUtc: null)
                : null;

    public static string Name(DeviceInformation? information) =>
        (information?.Manufacturer, information?.Model) switch
        {
            ({ } maker, { } model) => model.StartsWith(maker, StringComparison.OrdinalIgnoreCase) ? model : $"{maker} {model}",
            (null, { } model) => model,
            ({ } maker, null) => $"{maker} camera",
            _ => FallbackName,
        };

    public static string? ObjectClass(CameraSignal signal) => signal switch
    {
        CameraSignal.Person => "person",
        CameraSignal.Vehicle => "vehicle",
        CameraSignal.Animal => "animal",
        CameraSignal.Face => "face",
        CameraSignal.Package => "package",
        _ => null,
    };

    public static (string Type, DeviceEventPayload Payload)? Event(CameraReading reading) => reading.Signal switch
    {
        CameraSignal.Doorbell => (DeviceEventTypeTokens.CameraDoorbellPressed, new DeviceEventPayload()),
        CameraSignal.LineCrossed => (DeviceEventTypeTokens.Raw, new DeviceEventPayload(Raw: LineCrossed, Zone: reading.Rule)),
        _ => ObjectClass(reading.Signal) is { } objectClass
            ? (DeviceEventTypeTokens.CameraObjectDetected, new DeviceEventPayload(ObjectClass: objectClass, Zone: reading.Rule))
            : null,
    };

    public static DeviceReport Camera(
        Guid instance, string name, CameraDescription camera, SignalBoard board, DateTimeOffset at)
    {
        var id = CameraId(instance);
        var ptz = camera.Ptz;
        var hasMotion = board.Offers(CameraSignal.Motion);
        var events = EventTypes(board);
        var description = new DiscoveredCameraDevice(
            SourceId: id,
            FriendlyName: name,
            SourceTopic: null,
            Motion: hasMotion ? new DiscoveredToggleFeature(MotionKey, "Motion", IsControllable: false) : null,
            Pan: ptz?.PanTilt is { } pan ? PtzAxes.Pan(pan) : null,
            Tilt: ptz?.PanTilt is { } tilt ? PtzAxes.Tilt(tilt) : null,
            Zoom: ptz?.Zoom is not null
                ? new DiscoveredNumericFeature(ZoomKey, "Zoom", IsControllable: true, 0, 100, 1, "percent")
                : null,
            PtzPreset: ptz?.Presets is { Count: > 0 } presets
                ? new DiscoveredEnumFeature(PtzPresetKey, "Preset", IsControllable: true, [.. presets.Select(p => p.Name)])
                : null,
            PtzMoving: ptz is { HasPosition: true } ? PtzAxes.Moving : null)
        {
            AvailableEventTypes = events.Count > 0 ? events : null,
        };
        var motion = hasMotion ? board.State(CameraSignal.Motion) : null;
        var position = ptz is { HasPosition: true } ? camera.Position : null;
        var panTilt = ptz?.PanTilt is null ? null : position?.PanTilt;
        var zoom = ptz?.Zoom is { } range ? ZoomPercent(range, position?.Zoom) : null;
        var state = new CameraDevice(
            Id: Guid.Empty,
            SourceId: id,
            FriendlyName: name,
            Online: true,
            LastUpdateUtc: at,
            Motion: motion,
            Pan: panTilt is null ? null : PtzAxes.PanDegrees(panTilt),
            Tilt: panTilt is null ? null : PtzAxes.TiltDegrees(panTilt),
            Zoom: zoom,
            PtzMoving: position?.Moving);
        return new DeviceReport(id, description,
            string.Join('|', name, hasMotion, ptz?.PanTilt, ptz?.Zoom, string.Join(',', events),
                string.Join(',', ptz?.Presets.Select(p => p.Name) ?? [])),
            state,
            string.Join('|', motion, state.Pan, state.Tilt, zoom, state.PtzMoving));
    }

    private static List<string> EventTypes(SignalBoard board)
    {
        var types = new List<string>();
        if (Objects.Any(board.Offers))
        {
            types.Add(DeviceEventTypeTokens.CameraObjectDetected);
        }

        if (board.Offers(CameraSignal.Doorbell))
        {
            types.Add(DeviceEventTypeTokens.CameraDoorbellPressed);
        }

        if (board.Offers(CameraSignal.LineCrossed))
        {
            types.Add(DeviceEventTypeTokens.Raw);
        }

        return types;
    }

    public static DeviceReport Tamper(Guid instance, string name, SignalBoard board, DateTimeOffset at)
    {
        var tampered = board.State(CameraSignal.Tamper);
        var (id, label) = (TamperId(instance), $"{name} tamper");
        return new DeviceReport(id,
            new DiscoveredSensorDevice(id, label, SourceTopic: null,
                TamperDetected: new DiscoveredToggleFeature(TamperKey, "Tamper", IsControllable: false)),
            label,
            new SensorDevice(Guid.Empty, id, label, Online: true, at, TamperDetected: tampered),
            $"{tampered}");
    }

    public static DeviceReport Input(Guid instance, string name, string token, SignalBoard board, DateTimeOffset at)
    {
        var active = board.State(CameraSignal.DigitalInput, token);
        var (id, label) = (InputId(instance, token), $"{name} input {OnvifText.Printable(token, 40)}");
        return new DeviceReport(id,
            new DiscoveredSensorDevice(id, label, SourceTopic: null,
                ContactOpen: new DiscoveredToggleFeature(ContactKey, "Input", IsControllable: false)),
            label,
            new SensorDevice(Guid.Empty, id, label, Online: true, at, ContactOpen: active),
            $"{active}");
    }

    public static DeviceReport Relay(Guid instance, string name, string token, bool? active, DateTimeOffset at)
    {
        var (id, label) = (RelayId(instance, token), $"{name} relay {OnvifText.Printable(token, 40)}");
        return new DeviceReport(id,
            new DiscoveredSwitchDevice(id, label, SourceTopic: null,
                [new DiscoveredSwitchChannel(0, "Relay", RelayKey, IsControllable: true)]),
            label,
            active is { } on ? new SwitchDevice(Guid.Empty, id, label, Online: true, at, [new SwitchChannel(0, on)]) : null,
            active?.ToString());
    }

    private static int? ZoomPercent(ZoomRange range, double? position) =>
        position is { } x && x >= range.Min && x <= range.Max
            ? (int)Math.Round((x - range.Min) / (range.Max - range.Min) * 100, MidpointRounding.AwayFromZero)
            : null;

    public static double ZoomPosition(ZoomRange range, double percent) =>
        range.Min + (Math.Clamp(percent, 0, 100) / 100 * (range.Max - range.Min));
}
