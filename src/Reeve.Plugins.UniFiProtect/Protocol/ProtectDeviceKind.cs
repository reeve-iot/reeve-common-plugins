namespace Reeve.Plugins.UniFiProtect.Protocol;

internal enum ProtectDeviceKind
{
    Camera,
    Light,
    Sensor,
}

internal static class ProtectDeviceKinds
{
    public static IReadOnlyList<ProtectDeviceKind> All { get; } =
        [ProtectDeviceKind.Camera, ProtectDeviceKind.Light, ProtectDeviceKind.Sensor];

    public static string Collection(this ProtectDeviceKind kind) => kind switch
    {
        ProtectDeviceKind.Camera => "cameras",
        ProtectDeviceKind.Light => "lights",
        _ => "sensors",
    };

    public static string Singular(this ProtectDeviceKind kind) => kind switch
    {
        ProtectDeviceKind.Camera => "camera",
        ProtectDeviceKind.Light => "light",
        _ => "sensor",
    };

    public static ProtectDeviceKind? FromModelKey(string? modelKey) => modelKey switch
    {
        "camera" => ProtectDeviceKind.Camera,
        "light" => ProtectDeviceKind.Light,
        "sensor" => ProtectDeviceKind.Sensor,
        _ => null,
    };
}

internal readonly record struct ProtectDeviceRef(ProtectDeviceKind Kind, string Id)
{
    private const int MaxIdLength = 64;

    public string SourceId => $"{Kind.Singular()}-{Id}";

    public static bool IsUsableId(string? id)
        => id is { Length: > 0 and <= MaxIdLength } && id.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');

    public static ProtectDeviceRef? FromSourceId(string? sourceId)
    {
        if (sourceId is null)
        {
            return null;
        }

        foreach (var kind in ProtectDeviceKinds.All)
        {
            var prefix = kind.Singular() + "-";
            if (sourceId.StartsWith(prefix, StringComparison.Ordinal) && IsUsableId(sourceId[prefix.Length..]))
            {
                return new ProtectDeviceRef(kind, sourceId[prefix.Length..]);
            }
        }

        return null;
    }
}
