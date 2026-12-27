using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;

namespace Reeve.Plugins.DenonAvr;

internal sealed record DenonAvrProfile(int Port, DenonAvrDeviceInfo? Info, bool CommandInterface, string FriendlyName)
{
    public const int LegacyPort = 80;
    public const int HeosPort = 8080;

    public bool ReportsNowPlaying => Port != HeosPort;
}

internal sealed record DenonAvrZoneState(
    int Zone, DenonAvrZoneReading Reading, DenonAvrSourceList Sources, string? SoundModeReported,
    DenonAvrNowPlaying? NowPlaying, bool Paused, bool ReportsNowPlaying)
{
    public const int MaxVolumePercent = 98;
    private const double DecibelOffset = 80;

    public bool IsMain => Zone == 1;

    public bool HasSoundMode => IsMain && SoundModeReported is not null;

    public bool HasTransport => IsMain && Sources.HasNetworkAudio;

    public bool HasNowPlaying => HasTransport && ReportsNowPlaying;

    public bool NetworkAudioSelected =>
        Sources.FindByStatusCode(Reading.SourceCode)?.NetworkAudio
        ?? DenonAvrSourceList.IsNetworkAudioCode(Reading.SourceCode);

    public string? SoundMode => IsMain ? DenonAvrSoundModes.Match(SoundModeReported) : null;

    public int? VolumePercent => Reading.VolumeDecibel is { } decibel ? ToPercent(decibel) : null;

    public string? PlaybackState
    {
        get
        {
            if (Reading.On is not { } on) return null;
            if (!on) return MediaPlayerStateTokens.Off;
            if (NowPlaying is null) return MediaPlayerStateTokens.On;
            if (!NowPlaying.Playing) return MediaPlayerStateTokens.Idle;
            return Paused ? MediaPlayerStateTokens.Paused : MediaPlayerStateTokens.Playing;
        }
    }

    public static int ToPercent(double decibel) =>
        (int)Math.Round(Math.Clamp(decibel + DecibelOffset, 0, 100), MidpointRounding.AwayFromZero);

    public static double ToDecibel(double percent) =>
        Math.Round(Math.Clamp(percent, 0, MaxVolumePercent) * 2, MidpointRounding.AwayFromZero) / 2 - DecibelOffset;
}

internal static class DenonAvrStateMapper
{
    public const string SoundModeReportedKey = "soundModeReported";

    private static readonly string[] PowerStates = [MediaPlayerStateTokens.Off, MediaPlayerStateTokens.On];

    private static readonly string[] PlaybackStates =
    [
        MediaPlayerStateTokens.Off, MediaPlayerStateTokens.On, MediaPlayerStateTokens.Idle,
        MediaPlayerStateTokens.Playing, MediaPlayerStateTokens.Paused,
    ];

    private static readonly string[] HeosCommands =
        [MediaPlayerCommandTokens.Play, MediaPlayerCommandTokens.Pause, MediaPlayerCommandTokens.Stop];

    public static string SourceId(int zone) => zone == 1 ? "main" : $"zone{zone}";

    public static int? ZoneOf(string sourceId) => sourceId switch
    {
        "main" => 1,
        "zone2" => 2,
        "zone3" => 3,
        _ => null,
    };

    public static string FriendlyName(string receiverName, int zone) =>
        zone == 1 ? receiverName : $"{receiverName} Zone{zone}";

    public static IReadOnlyList<string> CommandTokens(DenonAvrZoneState state) =>
        state.ReportsNowPlaying ? MediaPlayerCommandTokens.All : HeosCommands;

    public static MediaPlayerDevice Map(string receiverName, DenonAvrZoneState state)
    {
        var builder = CanonicalDeviceBuilder
            .MediaPlayer(Guid.Empty, SourceId(state.Zone), FriendlyName(receiverName, state.Zone))
            .Online(true)
            .WithState(state.PlaybackState)
            .WithVolumePercent(state.VolumePercent)
            .WithIsMuted(state.Reading.Muted)
            .WithSource(state.Sources.NameOf(state.Reading.SourceCode));

        if (state.HasSoundMode)
        {
            builder.WithSoundMode(state.SoundMode);
            builder.AddUnmapped(new CanonicalUnmappedProperty(
                SoundModeReportedKey, UnmappedPropertyValueType.String,
                DenonAvrSoundModes.Normalize(state.SoundModeReported), "Sound mode reported by the receiver"));
        }

        if (state.NowPlaying is { Playing: true } playing)
            builder.WithMediaTitle(playing.Title).WithMediaArtist(playing.Artist);

        return builder.Build() with { IsOn = state.Reading.On };
    }

    public static string Signature(string receiverName, DenonAvrZoneState state) => string.Join('\u001f',
        state.Sources.Names.Prepend(receiverName).Append(state.HasSoundMode ? "soundMode" : "")
            .Append(state.HasTransport ? "transport" : "")
            .Append(state.HasNowPlaying ? "nowPlaying" : ""));

    public static DiscoveredMediaPlayerDevice Discover(string receiverName, DenonAvrZoneState state) =>
        new(SourceId(state.Zone), FriendlyName(receiverName, state.Zone), SourceTopic: null,
            State: new DiscoveredEnumFeature("state", "State", IsControllable: false,
                state.HasNowPlaying ? PlaybackStates : PowerStates),
            Volume: new DiscoveredNumericFeature("volume", "Volume", IsControllable: true,
                MinValue: 0, MaxValue: DenonAvrZoneState.MaxVolumePercent, Step: 1),
            IsMuted: new DiscoveredToggleFeature("isMuted", "Muted", IsControllable: true),
            Source: new DiscoveredEnumFeature("source", "Source", IsControllable: true, state.Sources.Names),
            SoundMode: state.HasSoundMode
                ? new DiscoveredEnumFeature("soundMode", "Sound mode", IsControllable: true, DenonAvrSoundModes.Selectable)
                : null,
            MediaTitle: state.HasNowPlaying ? new DiscoveredTextFeature("mediaTitle", "Title", IsControllable: false) : null,
            MediaArtist: state.HasNowPlaying ? new DiscoveredTextFeature("mediaArtist", "Artist", IsControllable: false) : null,
            Command: state.HasTransport
                ? new DiscoveredEnumFeature("command", "Command", IsControllable: true, CommandTokens(state))
                : null)
        {
            IsOn = new DiscoveredToggleFeature("isOn", "Power", IsControllable: true),
        };

    public static CapabilityAvailabilityDescriptor Describe(DenonAvrZoneState state)
    {
        var builder = CanonicalAvailability.For(DeviceType.MediaPlayer)
            .Enum("mediaplayer.state", controllable: false, state.HasNowPlaying ? PlaybackStates : PowerStates)
            .Toggle("mediaplayer.isOn", controllable: true)
            .Number("mediaplayer.volume", controllable: true, min: 0, max: DenonAvrZoneState.MaxVolumePercent, step: 1)
            .Toggle("mediaplayer.isMuted", controllable: true)
            .OpenEnum("mediaplayer.source", controllable: true, state.Sources.Names);

        if (state.HasSoundMode)
            builder.OpenEnum("mediaplayer.soundMode", controllable: true, DenonAvrSoundModes.Selectable);
        if (state.HasTransport)
            builder.Enum("mediaplayer.command", controllable: true, CommandTokens(state));
        if (state.HasNowPlaying)
            builder.Text("mediaplayer.mediaTitle", controllable: false)
                .Text("mediaplayer.mediaArtist", controllable: false);

        return builder.Build();
    }
}
