using System.Collections.Frozen;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Reolink.Api;

namespace Reeve.Plugins.Reolink;

internal static class ReolinkCanonical
{
    public const string MotionKey = "camera.motion";
    public const string NightVisionKey = "camera.nightVision";
    public const string NightVisionIlluminationKey = "camera.nightVisionIllumination";
    public const string LightKey = "camera.light";
    public const string LightBrightnessKey = "camera.lightBrightness";
    public const string StatusLightKey = "camera.statusLight";
    public const string ZoomKey = "camera.zoom";
    public const string PtzPresetKey = "camera.ptzPreset";
    public const string SirenKey = "siren.isOn";

    private const string Percent = "percent";

    public static readonly FrozenDictionary<string, string> NightVision = new Dictionary<string, string>
    {
        ["Auto"] = TriStateAutoTokens.Auto,
        ["Color"] = TriStateAutoTokens.Off,
        ["Black&White"] = TriStateAutoTokens.On,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static readonly FrozenDictionary<string, string> Illumination = new Dictionary<string, string>
    {
        ["Auto"] = TriStateAutoTokens.Auto,
        ["Off"] = TriStateAutoTokens.Off,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static readonly FrozenDictionary<string, bool> StatusLed = new Dictionary<string, bool>
    {
        ["On"] = true,
        ["Off"] = false,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static readonly FrozenDictionary<string, string> ObjectClasses = new Dictionary<string, string>
    {
        ["people"] = "person",
        ["vehicle"] = "vehicle",
        ["dog_cat"] = "animal",
        ["face"] = "face",
        ["package"] = "package",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static string CameraSourceId(Guid instanceId, string device, int channel) => $"reolink-{instanceId}-{device}-ch{channel}";

    public static string SirenSourceId(Guid instanceId, string device, int channel) => $"{CameraSourceId(instanceId, device, channel)}-siren";

    public static string SirenName(ReolinkChannel channel) => $"{channel.Name} siren";

    public static DiscoveredCameraDevice ToDiscovered(string sourceId, ReolinkChannel channel) =>
        new(
            SourceId: sourceId,
            FriendlyName: channel.Name,
            SourceTopic: null,
            Motion: channel.EventSource == ReolinkEventSource.None
                ? null
                : new DiscoveredToggleFeature(MotionKey, "Motion", IsControllable: false),
            NightVision: channel.DayNight is null
                ? null
                : new DiscoveredEnumFeature(NightVisionKey, "Night vision", IsControllable: true,
                    [TriStateAutoTokens.Auto, TriStateAutoTokens.Off, TriStateAutoTokens.On]),
            NightVisionIllumination: channel.InfraredLights is null
                ? null
                : new DiscoveredEnumFeature(NightVisionIlluminationKey, "Infrared lights", IsControllable: true,
                    [TriStateAutoTokens.Auto, TriStateAutoTokens.Off]),
            Zoom: channel.ZoomRange is { } range
                ? new DiscoveredNumericFeature(ZoomKey, "Zoom", IsControllable: true, 0, 100, 100.0 / (range.Max - range.Min), Percent)
                : null,
            PtzPreset: channel.Presets is { } presets
                ? new DiscoveredEnumFeature(PtzPresetKey, "Preset", IsControllable: true, [.. presets.Select(p => p.Name)])
                : null,
            StatusLight: channel.HasStatusLed
                ? new DiscoveredToggleFeature(StatusLightKey, "Status light", IsControllable: true)
                : null)
        {
            Light = channel.Floodlight is null
                ? null
                : new DiscoveredToggleFeature(LightKey, "Floodlight", IsControllable: true),
            LightBrightness = channel.FloodlightBrightness is null
                ? null
                : new DiscoveredNumericFeature(LightBrightnessKey, "Floodlight brightness", IsControllable: true, 0, 100, 1, Percent),
        };

    public static CameraDevice ToCanonical(string sourceId, ReolinkChannel channel, bool online, DateTimeOffset observedAt) =>
        new(
            Id: Guid.Empty,
            SourceId: sourceId,
            FriendlyName: channel.Name,
            Online: online,
            LastUpdateUtc: observedAt,
            Motion: channel.Detections?.Motion,
            NightVision: Token(NightVision, channel.DayNight),
            NightVisionIllumination: Token(Illumination, channel.InfraredLights),
            Zoom: ZoomPercent(channel),
            StatusLight: channel.StatusLed is { } led && StatusLed.TryGetValue(led, out var lit) ? lit : null)
        {
            Light = channel.Floodlight,
            LightBrightness = channel.FloodlightBrightness is >= 0 and <= 100 ? channel.FloodlightBrightness : null,
        };

    public static DiscoveredSirenDevice ToDiscoveredSiren(string sourceId, ReolinkChannel channel) =>
        new(sourceId, SirenName(channel), SourceTopic: null, IsOn: new DiscoveredToggleFeature(SirenKey, "Siren", IsControllable: true));

    public static SirenDevice ToCanonicalSiren(string sourceId, ReolinkChannel channel, bool online, bool sounding, DateTimeOffset observedAt) =>
        new(Guid.Empty, sourceId, SirenName(channel), online, observedAt, IsOn: sounding);

    public static string Signature(ReolinkChannel channel) =>
        string.Join('|',
            channel.Name,
            channel.Online,
            channel.EventSource,
            channel.DayNight is not null,
            channel.InfraredLights is not null,
            channel.Floodlight is not null,
            channel.FloodlightBrightness is not null,
            channel.HasStatusLed,
            channel.HasSiren,
            channel.ZoomRange,
            string.Join(',', channel.Presets?.Select(p => p.Name) ?? []));

    public static int ZoomPosition(ReolinkZoomRange range, double percent) =>
        range.Min + (int)Math.Round(Math.Clamp(percent, 0, 100) / 100 * (range.Max - range.Min), MidpointRounding.AwayFromZero);

    private static int? ZoomPercent(ReolinkChannel channel) =>
        channel is { ZoomRange: { } range, ZoomPosition: { } position } && position >= range.Min && position <= range.Max
            ? (int)Math.Round((position - range.Min) * 100.0 / (range.Max - range.Min), MidpointRounding.AwayFromZero)
            : null;

    private static string? Token(FrozenDictionary<string, string> table, string? vendor) =>
        vendor is not null && table.TryGetValue(vendor, out var token) ? token : null;
}
