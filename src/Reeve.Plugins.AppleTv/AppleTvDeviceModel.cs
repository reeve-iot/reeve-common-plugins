using System.Globalization;
using AppleTvControlLibrary.Protocol;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using Reeve.Plugins.AppleTv.Links;

namespace Reeve.Plugins.AppleTv;

internal sealed record AppleTvReading(
    SystemStatus Status, double? CompanionVolume, bool? KeyboardFocused, IReadOnlyDictionary<string, string> Apps, NowPlaying? NowPlaying)
{
    public bool? IsOn => Status switch
    {
        SystemStatus.Asleep => false,
        SystemStatus.Unknown => NowPlaying?.PoweredOn,
        _ => true,
    };

    public double? Volume => NowPlaying?.Volume ?? CompanionVolume;

    public static AppleTvReading Of(AppleTvSession session) => new(
        session.Companion.Status, session.Companion.Volume, session.Companion.KeyboardFocused, session.Companion.Apps,
        session.NowPlaying?.Read());
}

internal sealed record AppleTvShape(IReadOnlyList<string> Sources, bool HasVolume, bool HasNowPlaying)
{
    public bool Equals(AppleTvShape? other) =>
        other is not null && HasVolume == other.HasVolume && HasNowPlaying == other.HasNowPlaying && Sources.SequenceEqual(other.Sources);

    public override int GetHashCode() => HashCode.Combine(Sources.Count, HasVolume, HasNowPlaying);
}

internal static class AppleTvDeviceModel
{
    public const string IsOnKey = "mediaplayer.isOn";
    public const string StateKey = "mediaplayer.state";
    public const string VolumeKey = "mediaplayer.volume";
    public const string SourceKey = "mediaplayer.source";
    public const string CommandKey = "mediaplayer.command";
    public const string TitleKey = "mediaplayer.mediaTitle";
    public const string ArtistKey = "mediaplayer.mediaArtist";
    public const string PositionKey = "mediaplayer.position";
    public const string DurationKey = "mediaplayer.duration";

    public const string AppKey = "appletv.app";
    public const string AppIdKey = "appletv.appId";
    public const string AlbumKey = "appletv.album";
    public const string SeriesKey = "appletv.series";
    public const string SeasonKey = "appletv.season";
    public const string EpisodeKey = "appletv.episode";
    public const string ShuffleKey = "appletv.shuffle";
    public const string RepeatKey = "appletv.repeat";
    public const string KeyboardKey = "appletv.keyboardFocused";

    private static readonly string[] PlayerStates =
    [
        MediaPlayerStateTokens.On, MediaPlayerStateTokens.Off, MediaPlayerStateTokens.Idle,
        MediaPlayerStateTokens.Playing, MediaPlayerStateTokens.Paused, MediaPlayerStateTokens.Buffering,
    ];

    private static readonly string[] PowerStates = [MediaPlayerStateTokens.On, MediaPlayerStateTokens.Off];

    private static readonly string[] CompanionCommands =
    [
        MediaPlayerCommandTokens.Play, MediaPlayerCommandTokens.Pause, MediaPlayerCommandTokens.Next, MediaPlayerCommandTokens.Previous,
    ];

    public static IReadOnlyDictionary<string, string> AppIdsByName(IReadOnlyDictionary<string, string> apps)
    {
        var ids = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, name) in apps.OrderBy(app => app.Key, StringComparer.Ordinal))
            if (!string.IsNullOrWhiteSpace(name)) ids.TryAdd(name, id);
        return ids;
    }

    private static string[] States(AppleTvShape shape) => shape.HasNowPlaying ? PlayerStates : PowerStates;

    private static string[] Commands(AppleTvShape shape) =>
        shape.HasNowPlaying ? [.. MediaPlayerCommandTokens.All] : CompanionCommands;

    public static DiscoveredMediaPlayerDevice Discovered(string sourceId, string name, AppleTvShape shape) => new(
        sourceId, name, SourceTopic: null,
        State: new DiscoveredEnumFeature("state", "State", IsControllable: false, States(shape)),
        Volume: shape.HasVolume ? new DiscoveredNumericFeature("volume", "Volume", IsControllable: true, MinValue: 0, MaxValue: 100, Step: 1) : null,
        Source: shape.Sources.Count > 0 ? new DiscoveredEnumFeature("source", "App", IsControllable: true, shape.Sources) : null,
        MediaTitle: shape.HasNowPlaying ? new DiscoveredTextFeature("mediaTitle", "Title", IsControllable: false) : null,
        MediaArtist: shape.HasNowPlaying ? new DiscoveredTextFeature("mediaArtist", "Artist", IsControllable: false) : null,
        Command: new DiscoveredEnumFeature("command", "Command", IsControllable: true, Commands(shape)),
        UnmappedProperties: [.. Properties(shape)],
        Position: shape.HasNowPlaying ? new DiscoveredNumericFeature("position", "Position", IsControllable: true, MinValue: 0, MaxValue: null, Step: 1) : null,
        Duration: shape.HasNowPlaying ? new DiscoveredNumericFeature("duration", "Duration", IsControllable: false, MinValue: 0, MaxValue: null, Step: 1) : null)
    {
        IsOn = new DiscoveredToggleFeature("isOn", "Power", IsControllable: true),
    };

    private static IEnumerable<DiscoveredUnmappedProperty> Properties(AppleTvShape shape)
    {
        var known = Describe(new AppleTvReading(SystemStatus.Unknown, null, null, new Dictionary<string, string>(), new NowPlaying(PlaybackPhase.Idle)));
        return known.Where(p => shape.HasNowPlaying || p.Key == KeyboardKey)
            .Concat(AppleTvRawCommand.Properties(shape.HasNowPlaying))
            .Select(p => new DiscoveredUnmappedProperty(
                p.Key, p.DisplayName!, IsControllable: p.Writable, p.ValueType.ToString(), AllowedValues: p.AllowedValues));
    }

    public static CapabilityAvailabilityDescriptor Descriptor(AppleTvShape shape)
    {
        var builder = CanonicalAvailability.For(DeviceType.MediaPlayer)
            .Toggle(IsOnKey, controllable: true)
            .Enum(StateKey, controllable: false, States(shape))
            .Enum(CommandKey, controllable: true, Commands(shape));
        if (shape.Sources.Count > 0) builder.OpenEnum(SourceKey, controllable: true, shape.Sources);
        if (shape.HasVolume) builder.Number(VolumeKey, controllable: true, min: 0, max: 100, step: 1);
        if (shape.HasNowPlaying)
        {
            builder.Text(TitleKey, controllable: false)
                .Text(ArtistKey, controllable: false)
                .Number(PositionKey, controllable: true, min: 0)
                .Number(DurationKey, controllable: false, min: 0);
        }

        return builder.Build();
    }

    public static MediaPlayerDevice Canonical(string sourceId, string name, AppleTvReading reading)
    {
        var playing = reading.IsOn is false ? null : reading.NowPlaying;
        var builder = CanonicalDeviceBuilder.MediaPlayer(Guid.Empty, sourceId, name).Online(true)
            .WithVolumePercent(reading.IsOn is false || reading.Volume is not { } volume
                ? null
                : (int)Math.Round(Math.Clamp(volume, 0, 100), MidpointRounding.AwayFromZero))
            .WithSource(playing?.AppId is { } id ? reading.Apps.GetValueOrDefault(id) : null)
            .WithMediaTitle(playing?.Title)
            .WithMediaArtist(playing?.Artist)
            .WithPosition(playing?.Position)
            .WithDuration(playing?.Duration)
            .AddUnmapped(Describe(reading with { NowPlaying = playing }).Where(p => p.CurrentValue is not null)
                .Concat(AppleTvRawCommand.Properties(reading.NowPlaying is not null)));
        if (StateOf(reading) is { } state) builder.WithState(state);
        return builder.Build() with { IsOn = reading.IsOn };
    }

    private static string? StateOf(AppleTvReading reading)
    {
        if (reading.IsOn is false) return MediaPlayerStateTokens.Off;
        return reading.NowPlaying?.Phase switch
        {
            PlaybackPhase.Playing => MediaPlayerStateTokens.Playing,
            PlaybackPhase.Paused => MediaPlayerStateTokens.Paused,
            PlaybackPhase.Loading => MediaPlayerStateTokens.Buffering,
            PlaybackPhase.Stopped or PlaybackPhase.Idle => MediaPlayerStateTokens.Idle,
            _ => reading.IsOn is true ? MediaPlayerStateTokens.On : null,
        };
    }

    private static CanonicalUnmappedProperty[] Describe(AppleTvReading reading)
    {
        var playing = reading.NowPlaying;
        return
        [
            Property(AppKey, "App", UnmappedPropertyValueType.String, playing?.AppName ?? (playing?.AppId is { } id ? reading.Apps.GetValueOrDefault(id) : null)),
            Property(AppIdKey, "App identifier", UnmappedPropertyValueType.String, playing?.AppId),
            Property(AlbumKey, "Album", UnmappedPropertyValueType.String, playing?.Album),
            Property(SeriesKey, "Series", UnmappedPropertyValueType.String, playing?.Series),
            Property(SeasonKey, "Season", UnmappedPropertyValueType.Number, playing?.Season?.ToString(CultureInfo.InvariantCulture)),
            Property(EpisodeKey, "Episode", UnmappedPropertyValueType.Number, playing?.Episode?.ToString(CultureInfo.InvariantCulture)),
            Property(ShuffleKey, "Shuffle", UnmappedPropertyValueType.Boolean, Flag(playing?.Shuffle)),
            Property(RepeatKey, "Repeat", UnmappedPropertyValueType.Enum, playing?.Repeat, RepeatTokens.Everything),
            Property(KeyboardKey, "Text field focused", UnmappedPropertyValueType.Boolean, Flag(reading.KeyboardFocused)),
        ];
    }

    private static CanonicalUnmappedProperty Property(
        string key, string name, UnmappedPropertyValueType type, string? value, IReadOnlyList<string>? allowed = null) =>
        new(key, type, value, name, allowed);

    private static string? Flag(bool? value) => value switch { true => "true", false => "false", null => null };
}
