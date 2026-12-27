using Reeve.Plugins.Shared.Onvif;

namespace Reeve.Plugins.Onvif.Camera;

internal sealed record CameraServices(Uri Device, Uri? Media, Uri? Media2, Uri? Ptz, Uri? Events);

internal sealed record DeviceInformation(string? Manufacturer, string? Model, string? Firmware);

internal sealed record VideoProfile(string Token, string Name)
{
    public bool FromMedia2 { get; init; }

    public string? Encoding { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    public string? Source { get; init; }

    public string? SourceConfiguration { get; init; }

    public string? PtzNode { get; init; }

    public bool HasPtz { get; init; }

    public string Label => Encoding is null ? Name : $"{Name} ({Encoding} {Width}x{Height})";
}

internal readonly record struct ZoomRange(double Min, double Max);

internal sealed record PtzPreset(string Token, string Name);

internal sealed record PtzOffer(string ProfileToken, PtzRange? PanTilt, ZoomRange? Zoom, IReadOnlyList<PtzPreset> Presets)
{
    public bool HasPosition => PanTilt is not null || Zoom is not null;
}

internal sealed record PtzPosition(PtzStatus PanTilt, double? Zoom, bool? Moving);

internal sealed record RelayOutput(string Token, bool ReturnsByItself, TimeSpan Delay);

internal sealed record CameraDescription(
    CameraServices Services,
    DeviceInformation? Information,
    IReadOnlyList<VideoProfile> Profiles,
    VideoProfile? Video,
    PtzOffer? Ptz,
    PtzPosition? Position,
    IReadOnlyList<RelayOutput> Relays,
    IReadOnlyList<string> Unread,
    bool Incomplete);
