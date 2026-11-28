using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Building;

namespace Reeve.Plugins.DLNA;

internal sealed class DlnaStateInputs
{
    public string? TransportState { get; set; }
    public int? VolumePercent { get; set; }
    public bool? Muted { get; set; }
    public string? Title { get; set; }
    public string? Artist { get; set; }
    public double? PositionSeconds { get; set; }
    public double? DurationSeconds { get; set; }
    public string? Source { get; set; }
    public IReadOnlyList<CanonicalUnmappedProperty>? Unmapped { get; set; }
}

internal static class DlnaStateMapper
{
    public static MediaPlayerDevice Map(Guid id, string sourceId, string friendlyName, DlnaStateInputs inp)
    {
        var b = CanonicalDeviceBuilder.MediaPlayer(id, sourceId, friendlyName).Online(true);

        if (inp.TransportState is { } ts)
            b.WithState(DlnaCanonicalMaps.TransportState.MapOrDefault(ts, MediaPlayerStateTokens.On));
        if (inp.VolumePercent is { } v) b.WithVolumePercent(v);
        if (inp.Muted is { } m) b.WithIsMuted(m);
        if (inp.Title is { } t) b.WithMediaTitle(t);
        if (inp.Artist is { } a) b.WithMediaArtist(a);
        if (inp.Source is { } s) b.WithSource(s);
        if (inp.PositionSeconds is { } p) b.WithPosition(p);
        if (inp.DurationSeconds is { } d) b.WithDuration(d);
        if (inp.Unmapped is { Count: > 0 } u) b.AddUnmapped(u);

        return b.Build();
    }
}
