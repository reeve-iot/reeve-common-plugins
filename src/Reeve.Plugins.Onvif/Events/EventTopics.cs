using System.Collections.Frozen;

namespace Reeve.Plugins.Onvif.Events;

internal static class EventTopics
{
    public const string ObjectClassesItem = "ClassTypes";

    private static readonly FrozenDictionary<string, CameraSignal> ByTopic = new Dictionary<string, CameraSignal>
    {
        ["VideoSource/MotionAlarm"] = CameraSignal.Motion,
        ["RuleEngine/CellMotionDetector/Motion"] = CameraSignal.Motion,
        ["RuleEngine/MotionRegionDetector/Motion"] = CameraSignal.Motion,
        ["RuleEngine/FieldDetector/ObjectsInside"] = CameraSignal.Motion,
        ["RuleEngine/MotionDetector/Detection"] = CameraSignal.Motion,
        ["RuleEngine/PirMotionDetector/Detection"] = CameraSignal.Motion,
        ["RuleEngine/TamperDetector/Tamper"] = CameraSignal.Tamper,
        ["VideoSource/GlobalSceneChange/AnalyticsService"] = CameraSignal.Tamper,
        ["VideoSource/GlobalSceneChange/ImagingService"] = CameraSignal.Tamper,
        ["VideoSource/GlobalSceneChange/RecordingService"] = CameraSignal.Tamper,
        ["RuleEngine/MyRuleDetector/PeopleDetect"] = CameraSignal.Person,
        ["UserAlarm/IVA/HumanShapeDetect"] = CameraSignal.Person,
        ["RuleEngine/MyRuleDetector/VehicleDetect"] = CameraSignal.Vehicle,
        ["RuleEngine/MyRuleDetector/DogCatDetect"] = CameraSignal.Animal,
        ["RuleEngine/MyRuleDetector/FaceDetect"] = CameraSignal.Face,
        ["RuleEngine/FaceDetector/Face"] = CameraSignal.Face,
        ["RuleEngine/MyRuleDetector/Package"] = CameraSignal.Package,
        ["RuleEngine/MyRuleDetector/Visitor"] = CameraSignal.Doorbell,
        ["RuleEngine/RingDetector/Detection"] = CameraSignal.Doorbell,
        ["RuleEngine/LineDetector/Crossed"] = CameraSignal.LineCrossed,
        ["Device/Trigger/DigitalInput"] = CameraSignal.DigitalInput,
        ["Device/Trigger/Relay"] = CameraSignal.Relay,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenSet<string> NamedByItem = new[]
    {
        "RuleEngine/CellMotionDetector/Intrusion",
        "RuleEngine/CellMotionDetector/LineCross",
        "RuleEngine/CellMotionDetector/People",
        "RuleEngine/CellMotionDetector/Tamper",
        "RuleEngine/CellMotionDetector/TpSmartEvent",
        "RuleEngine/LineCrossDetector/LineCross",
        "RuleEngine/PeopleDetector/People",
        "RuleEngine/TPSmartEventDetector/TPSmartEvent",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, CameraSignal> ByItem = new Dictionary<string, CameraSignal>
    {
        ["IsPeople"] = CameraSignal.Person,
        ["IsVehicle"] = CameraSignal.Vehicle,
        ["IsPet"] = CameraSignal.Animal,
        ["IsPackageDeliver"] = CameraSignal.Package,
        ["IsPackagePickup"] = CameraSignal.Package,
        ["IsLineCross"] = CameraSignal.LineCrossed,
        ["IsTamper"] = CameraSignal.Tamper,
        ["IsIntrusion"] = CameraSignal.Motion,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static readonly FrozenDictionary<string, CameraSignal> ByObjectClass = new Dictionary<string, CameraSignal>
    {
        ["Human"] = CameraSignal.Person,
        ["Person"] = CameraSignal.Person,
        ["Vehicle"] = CameraSignal.Vehicle,
        ["Animal"] = CameraSignal.Animal,
        ["Pet"] = CameraSignal.Animal,
        ["Face"] = CameraSignal.Face,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static bool ListsObjects(string topic) => topic == "RuleEngine/ObjectDetection/Object";

    public static bool IsNamedByItem(string topic) => NamedByItem.Contains(topic);

    public static CameraSignal? OfItem(string item) => ByItem.TryGetValue(item, out var signal) ? signal : null;

    public static CameraSignal? Of(string topic) => ByTopic.TryGetValue(topic, out var signal) ? signal : null;

    public static IEnumerable<CameraSignal> Announced(string topic, IEnumerable<string> items)
    {
        if (ListsObjects(topic))
        {
            return [CameraSignal.Person, CameraSignal.Vehicle, CameraSignal.Animal];
        }

        if (IsNamedByItem(topic))
        {
            return items.Select(OfItem).OfType<CameraSignal>();
        }

        return Of(topic) is { } signal ? [signal] : [];
    }

    public static string Normalize(string topic) =>
        string.Join('/', topic.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(segment => segment[(segment.IndexOf(':') + 1)..]));
}
