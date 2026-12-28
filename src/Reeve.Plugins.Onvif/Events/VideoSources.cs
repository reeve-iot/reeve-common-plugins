using Reeve.Plugins.Onvif.Camera;

namespace Reeve.Plugins.Onvif.Events;

internal sealed class VideoSources
{
    private readonly HashSet<string>? _own;

    private VideoSources(HashSet<string>? own) => _own = own;

    public static VideoSources Of(IReadOnlyList<VideoProfile> profiles, VideoProfile? chosen) =>
        chosen is null || profiles.Select(p => p.Source).Where(source => source is not null).Distinct().Count() < 2
            ? new VideoSources(null)
            : new VideoSources([.. profiles.Where(p => p.Source == chosen.Source)
                .SelectMany(p => new[] { p.Source, p.SourceConfiguration }).OfType<string>()]);

    public bool Admits(string? token) => _own is null || token is null || _own.Contains(token);
}
