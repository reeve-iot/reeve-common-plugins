using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Commands;

namespace Reeve.Plugins.Sonos;

internal static class SonosCanonicalMaps
{
    internal const string SourceLineIn = "Line-in";
    internal const string SourceTv = "TV";
    internal const string SourceAirPlay = "AirPlay";
    internal const string SourceSpotifyConnect = "Spotify Connect";

    internal const string TransportPlaying = "PLAYING";
    internal const string TransportTransitioning = "TRANSITIONING";
    internal const string TransportPaused = "PAUSED_PLAYBACK";
    internal const string TransportStopped = "STOPPED";

    private static readonly string[] LineInOnlyModels = ["CONNECT", "CONNECT:AMP", "PORT", "PLAY:5"];
    private static readonly string[] TvOnlyModels = ["ARC", "BEAM", "PLAYBAR", "PLAYBASE", "ULTRA"];
    private static readonly string[] LineInAndTvModels = ["AMP"];

    public static readonly WireMap<string> CommandAction = WireMap.Tokens(MediaPlayerCommandTokens.All)
        .Map(MediaPlayerCommandTokens.Play, "Play")
        .Map(MediaPlayerCommandTokens.Pause, "Pause")
        .Map(MediaPlayerCommandTokens.Stop, "Stop")
        .Map(MediaPlayerCommandTokens.Next, "Next")
        .Map(MediaPlayerCommandTokens.Previous, "Previous")
        .Build();

    public static string? SourceName(SonosMusicSource source) => source switch
    {
        SonosMusicSource.LineIn => SourceLineIn,
        SonosMusicSource.Tv => SourceTv,
        SonosMusicSource.AirPlay => SourceAirPlay,
        SonosMusicSource.SpotifyConnect => SourceSpotifyConnect,
        _ => null,
    };

    public static IReadOnlyList<string> InputsOf(string? modelName)
    {
        var model = modelName?.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.ToUpperInvariant() ?? "";
        if (LineInOnlyModels.Contains(model)) return [SourceLineIn];
        if (TvOnlyModels.Contains(model)) return [SourceTv];
        if (LineInAndTvModels.Contains(model)) return [SourceLineIn, SourceTv];
        return [];
    }

    public static IReadOnlyList<string> SourceList(string? coordinatorModelName, IEnumerable<SonosFavorite> favorites)
    {
        var sources = InputsOf(coordinatorModelName).ToList();
        foreach (var favorite in favorites)
            if (!sources.Contains(favorite.Title)) sources.Add(favorite.Title);
        return sources;
    }

    public static (bool Shuffle, string Repeat)? PlayMode(string? playMode) => playMode switch
    {
        "NORMAL" => (false, RepeatOff),
        "REPEAT_ALL" => (false, RepeatAll),
        "REPEAT_ONE" => (false, RepeatOne),
        "SHUFFLE" => (true, RepeatAll),
        "SHUFFLE_NOREPEAT" => (true, RepeatOff),
        "SHUFFLE_REPEAT_ONE" => (true, RepeatOne),
        _ => null,
    };

    internal const string RepeatOff = "off";
    internal const string RepeatAll = "all";
    internal const string RepeatOne = "one";
    internal static readonly IReadOnlyList<string> RepeatModes = [RepeatOff, RepeatAll, RepeatOne];
}
