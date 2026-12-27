using System.Text.Json.Nodes;

namespace Reeve.Plugins.Reolink.Api;

internal sealed record ReolinkHost(string Name, string Model, int RtspPort, bool RtspEnabled, IReadOnlyList<ReolinkChannel> Channels);

internal enum ReolinkEventSource
{
    None,
    Events,
    MotionAndAi,
}

internal sealed record ReolinkPreset(int Id, string Name);

internal sealed record ReolinkZoomRange(int Min, int Max);

internal sealed record ReolinkChannel(
    int Index,
    string Name,
    bool Online,
    ReolinkEventSource EventSource = ReolinkEventSource.None,
    bool ReportsAi = false,
    bool HasSiren = false,
    bool HasStatusLed = false,
    string? DayNight = null,
    JsonObject? Isp = null,
    string? InfraredLights = null,
    bool? Floodlight = null,
    int? FloodlightBrightness = null,
    string? StatusLed = null,
    ReolinkZoomRange? ZoomRange = null,
    int? ZoomPosition = null,
    IReadOnlyList<ReolinkPreset>? Presets = null,
    ReolinkDetections? Detections = null);

internal sealed record ReolinkDetections(bool? Motion, IReadOnlySet<string> SupportedAi, IReadOnlySet<string> ActiveAi, bool Doorbell, bool Visitor)
{
    public static ReolinkDetections Nothing { get; } =
        new(null, new HashSet<string>(), new HashSet<string>(), Doorbell: false, Visitor: false);
}
