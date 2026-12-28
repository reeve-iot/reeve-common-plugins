using System.Globalization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Commands;

namespace Reeve.Plugins.Sonos;

internal enum SonosTarget { Speaker, Coordinator }

internal enum SonosIntent { Setup, Play, Pause, Stop, Next, Previous, Seek }

internal sealed record SonosStep(
    SonosTarget Target, SonosService Service, string Action,
    IReadOnlyList<(string Name, string Value)> Args, SonosIntent Intent = SonosIntent.Setup,
    bool WaitsForMusicService = false);

internal static class SonosCommandPlan
{
    private const string InstanceId = "InstanceID";
    private static readonly string[] TransitionErrors = ["701", "711", "712"];

    public static bool IsTransitionError(string errorCode) => TransitionErrors.Contains(errorCode);

    public static bool HasEndState(SonosIntent intent) =>
        intent is SonosIntent.Play or SonosIntent.Pause or SonosIntent.Stop;

    public static bool IsAlreadyThere(SonosIntent intent, string? transportState) => intent switch
    {
        SonosIntent.Play => transportState is SonosCanonicalMaps.TransportPlaying or SonosCanonicalMaps.TransportTransitioning,
        SonosIntent.Pause => transportState is SonosCanonicalMaps.TransportPaused or SonosCanonicalMaps.TransportStopped,
        SonosIntent.Stop => transportState is SonosCanonicalMaps.TransportStopped,
        _ => false,
    };

    public static string Refused(SonosStep step) => step.Intent switch
    {
        SonosIntent.Play => "refused to play: there may be nothing it can play",
        SonosIntent.Pause => "refused to pause and is not paused: what is playing may not allow pausing",
        SonosIntent.Stop => "refused to stop and is not stopped",
        SonosIntent.Next => "refused to skip to the next track: there is none, or what is playing cannot be skipped",
        SonosIntent.Previous => "refused to go back to the previous track: there is none, or what is playing cannot be skipped",
        _ => $"refused to seek to {step.Args.Single(a => a.Name == "Target").Value}: the position is past the end of the track, "
            + "or what is playing does not allow seeking",
    };

    public static IReadOnlyList<SonosStep> Build(
        DeviceCommand command, string coordinatorUid, IReadOnlyList<string> inputs, IReadOnlyList<SonosFavorite> favorites)
    {
        var reader = new DeviceCommandReader(command);
        var steps = new List<SonosStep>();

        if (reader.GetOpenEnumText("mediaplayer.source") is { } source)
            steps.AddRange(SelectSource(source, coordinatorUid, inputs, favorites));

        if (reader.GetNumber("mediaplayer.volume") is { } percent)
            steps.Add(new(SonosTarget.Speaker, SonosService.RenderingControl, "SetVolume",
                [(InstanceId, "0"), ("Channel", "Master"), ("DesiredVolume", Whole(Math.Clamp(percent, 0d, 100d)))]));

        if (reader.GetToggle("mediaplayer.isMuted") is { } muted)
            steps.Add(new(SonosTarget.Speaker, SonosService.RenderingControl, "SetMute",
                [(InstanceId, "0"), ("Channel", "Master"), ("DesiredMute", muted ? "1" : "0")]));

        if (reader.GetNumber("mediaplayer.position") is { } seconds)
            steps.Add(new(SonosTarget.Coordinator, SonosService.AvTransport, "Seek",
                [(InstanceId, "0"), ("Unit", "REL_TIME"), ("Target", RelativeTime(seconds))], SonosIntent.Seek));

        if (reader.GetTokenWire("mediaplayer.command", SonosCanonicalMaps.CommandAction) is { } action)
            steps.Add(Transport(action, action == "Play" ? [(InstanceId, "0"), ("Speed", "1")] : [(InstanceId, "0")]));

        if (steps.Count == 0)
            throw new InvalidOperationException("The command carries no value a Sonos speaker accepts.");
        return steps;
    }

    private static IEnumerable<SonosStep> SelectSource(
        string source, string coordinatorUid, IReadOnlyList<string> inputs, IReadOnlyList<SonosFavorite> favorites)
    {
        if (inputs.Contains(source))
        {
            var uri = source == SonosCanonicalMaps.SourceLineIn
                ? $"x-rincon-stream:{coordinatorUid}"
                : $"x-sonos-htastream:{coordinatorUid}:spdif";
            return [SetUri(uri, "")];
        }

        var matches = favorites.Where(f => f.Title == source).ToList();
        if (matches.Count != 1)
            throw new InvalidOperationException(matches.Count == 0
                ? $"'{source}' is neither an input of this speaker nor a Sonos favourite. Pick one of the listed sources."
                : $"{matches.Count} Sonos favourites are named '{source}', so the name does not say which to play. Rename one in the Sonos app.");

        var favorite = matches[0];
        if (favorite.PlaysDirectly)
            return [SetUri(favorite.Uri, favorite.Metadata) with { WaitsForMusicService = true }, Play()];

        return
        [
            new(SonosTarget.Coordinator, SonosService.AvTransport, "RemoveAllTracksFromQueue", [(InstanceId, "0")]),
            new(SonosTarget.Coordinator, SonosService.AvTransport, "AddURIToQueue",
            [
                (InstanceId, "0"), ("EnqueuedURI", favorite.Uri), ("EnqueuedURIMetaData", favorite.Metadata),
                ("DesiredFirstTrackNumberEnqueued", "0"), ("EnqueueAsNext", "0"),
            ], WaitsForMusicService: true),
            SetUri($"x-rincon-queue:{coordinatorUid}#0", ""),
            new(SonosTarget.Coordinator, SonosService.AvTransport, "Seek", [(InstanceId, "0"), ("Unit", "TRACK_NR"), ("Target", "1")]),
            Play(),
        ];
    }

    private static SonosStep SetUri(string uri, string metadata) =>
        new(SonosTarget.Coordinator, SonosService.AvTransport, "SetAVTransportURI",
            [(InstanceId, "0"), ("CurrentURI", uri), ("CurrentURIMetaData", metadata)]);

    private static SonosStep Play() =>
        new(SonosTarget.Coordinator, SonosService.AvTransport, "Play", [(InstanceId, "0"), ("Speed", "1")],
            WaitsForMusicService: true);

    private static SonosStep Transport(string action, IReadOnlyList<(string, string)> args) =>
        new(SonosTarget.Coordinator, SonosService.AvTransport, action, args, Enum.Parse<SonosIntent>(action));

    private static string Whole(double value) =>
        ((int)Math.Round(value, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture);

    private static string RelativeTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, Math.Floor(seconds)));
        return string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours}:{time.Minutes:D2}:{time.Seconds:D2}");
    }
}
