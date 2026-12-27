using System.Globalization;
using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Building;

namespace Reeve.Plugins.Sonos;

internal sealed record SonosReading(
    string ZoneName,
    int? Volume,
    bool? Muted,
    string? TransportState,
    SonosTrack? Track,
    string? PlayMode,
    string CoordinatorName,
    IReadOnlyList<string> GroupMemberNames,
    SonosBattery? Battery);

internal sealed record SonosMedia(
    string State, string? Title, string? Artist, string? Album, string? Source,
    double? Position, double? Duration, int? QueuePosition)
{
    public static SonosMedia From(string? transportState, SonosTrack? track)
    {
        string? title = null, artist = null, album = null, source = null;
        double? position = null, duration = null;
        int? queuePosition = null;

        if (track is { Uri.Length: > 0 })
        {
            var kind = SonosTrack.Classify(track.Uri);
            source = SonosCanonicalMaps.SourceName(kind);
            if (kind is SonosMusicSource.LineIn or SonosMusicSource.Tv)
            {
                title = source;
            }
            else
            {
                (title, artist, album, queuePosition) = (track.Title, track.Artist, track.Album, track.QueuePosition);
                if (track.PositionSeconds > 0 || track.DurationSeconds > 0)
                {
                    position = track.PositionSeconds;
                    duration = track.DurationSeconds > 0 ? track.DurationSeconds : null;
                }
            }
        }

        return new SonosMedia(StateOf(transportState, title), title, artist, album, source, position, duration, queuePosition);
    }

    private static string StateOf(string? transportState, string? title) => transportState switch
    {
        SonosCanonicalMaps.TransportPlaying => MediaPlayerStateTokens.Playing,
        SonosCanonicalMaps.TransportTransitioning => MediaPlayerStateTokens.Buffering,
        SonosCanonicalMaps.TransportPaused or SonosCanonicalMaps.TransportStopped when title is not null => MediaPlayerStateTokens.Paused,
        _ => MediaPlayerStateTokens.Idle,
    };
}

internal static class SonosStateMapper
{
    internal const string AlbumKey = "sonos.album";
    internal const string ShuffleKey = "sonos.shuffle";
    internal const string RepeatKey = "sonos.repeat";
    internal const string QueuePositionKey = "sonos.queuePosition";
    internal const string GroupCoordinatorKey = "sonos.groupCoordinator";
    internal const string GroupMembersKey = "sonos.groupMembers";
    internal const string BatteryLevelKey = "sonos.batteryLevel";
    internal const string PowerSourceKey = "sonos.powerSource";
    internal const string ChargingKey = "sonos.charging";

    public static MediaPlayerDevice Map(string uid, SonosReading reading)
    {
        var media = SonosMedia.From(reading.TransportState, reading.Track);
        var builder = CanonicalDeviceBuilder.MediaPlayer(Guid.Empty, uid, reading.ZoneName).Online(true)
            .WithState(media.State)
            .WithVolumePercent(reading.Volume)
            .WithIsMuted(reading.Muted)
            .WithSource(media.Source)
            .WithMediaTitle(media.Title)
            .WithMediaArtist(media.Artist)
            .WithPosition(media.Position)
            .WithDuration(media.Duration);

        builder.AddUnmapped(Unmapped(reading, media));
        return builder.Build();
    }

    private static IEnumerable<CanonicalUnmappedProperty> Unmapped(SonosReading reading, SonosMedia media)
    {
        if (media.Album is { } album)
            yield return new(AlbumKey, UnmappedPropertyValueType.String, album, "Album");
        if (media.QueuePosition is { } queuePosition)
            yield return new(QueuePositionKey, UnmappedPropertyValueType.Number, Invariant(queuePosition), "Queue position");

        if (SonosCanonicalMaps.PlayMode(reading.PlayMode) is var (shuffle, repeat))
        {
            yield return new(ShuffleKey, UnmappedPropertyValueType.Boolean, Bool(shuffle), "Shuffle");
            yield return new(RepeatKey, UnmappedPropertyValueType.Enum, repeat, "Repeat", SonosCanonicalMaps.RepeatModes);
        }

        yield return new(GroupCoordinatorKey, UnmappedPropertyValueType.String, reading.CoordinatorName, "Group coordinator");
        yield return new(GroupMembersKey, UnmappedPropertyValueType.Json,
            new JsonArray(reading.GroupMemberNames.Select(n => (JsonNode)JsonValue.Create(n)).ToArray()).ToJsonString(), "Group members");

        if (reading.Battery is not { } battery) yield break;
        if (battery.Level is { } level)
            yield return new(BatteryLevelKey, UnmappedPropertyValueType.Number, Invariant(level), "Battery level", Unit: "%");
        if (battery.PowerSource is { } powerSource)
            yield return new(PowerSourceKey, UnmappedPropertyValueType.String, powerSource, "Power source");
        if (battery.Charging is { } charging)
            yield return new(ChargingKey, UnmappedPropertyValueType.Boolean, Bool(charging), "Charging");
    }

    private static string Invariant(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Bool(bool value) => value ? "true" : "false";
}
