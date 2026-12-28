using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using Reeve.PluginAuthoring.Commands;
using Reeve.Plugins.AndroidTvRemote.Protocol;

namespace Reeve.Plugins.AndroidTvRemote;

internal sealed record AndroidTvRemoteShape(bool HasVolume, bool HasCurrentApp);

internal static class AndroidTvRemoteDeviceModel
{
    public const string IsOnKey = "mediaplayer.isOn";
    public const string StateKey = "mediaplayer.state";
    public const string VolumeKey = "mediaplayer.volume";
    public const string IsMutedKey = "mediaplayer.isMuted";
    public const string SourceKey = "mediaplayer.source";
    public const string CommandKey = "mediaplayer.command";
    public const string AppIdKey = "androidtv.appId";

    private const string AppIdName = "App identifier";

    public static readonly WireMap<string> CommandKeys = WireMap.Tokens(MediaPlayerCommandTokens.All)
        .Map(MediaPlayerCommandTokens.Play, "play")
        .Map(MediaPlayerCommandTokens.Pause, "pause")
        .Map(MediaPlayerCommandTokens.Stop, "stop")
        .Map(MediaPlayerCommandTokens.Next, "next")
        .Map(MediaPlayerCommandTokens.Previous, "previous")
        .Build();

    private static readonly string[] ReportedStates = [MediaPlayerStateTokens.On, MediaPlayerStateTokens.Off];

    public static DiscoveredMediaPlayerDevice Discovered(AndroidTvRemoteSettings tv, AndroidTvRemoteShape shape) => new(
        tv.DeviceId, tv.Name, SourceTopic: null,
        State: new DiscoveredEnumFeature("state", "State", IsControllable: false, ReportedStates),
        Volume: shape.HasVolume ? new DiscoveredNumericFeature("volume", "Volume", IsControllable: true, MinValue: 0, MaxValue: 100, Step: 1) : null,
        IsMuted: shape.HasVolume ? new DiscoveredToggleFeature("isMuted", "Muted", IsControllable: true) : null,
        Source: tv.Apps.Count > 0 ? new DiscoveredEnumFeature("source", "App", IsControllable: true, Sources(tv)) : null,
        Command: new DiscoveredEnumFeature("command", "Command", IsControllable: true, MediaPlayerCommandTokens.All),
        UnmappedProperties: [.. Properties(shape)])
    {
        IsOn = new DiscoveredToggleFeature("isOn", "Power", IsControllable: true),
    };

    private static IEnumerable<DiscoveredUnmappedProperty> Properties(AndroidTvRemoteShape shape)
    {
        var raw = AndroidTvRemoteRawCommand.Properties.Select(p => new DiscoveredUnmappedProperty(
            p.Key, p.DisplayName!, IsControllable: p.Writable, p.ValueType.ToString(),
            AllowedValues: p.AllowedValues, Description: p.Description));
        return shape.HasCurrentApp
            ? raw.Prepend(new DiscoveredUnmappedProperty(AppIdKey, AppIdName, IsControllable: false, nameof(UnmappedPropertyValueType.String)))
            : raw;
    }

    public static CapabilityAvailabilityDescriptor Descriptor(AndroidTvRemoteSettings tv, AndroidTvRemoteShape shape)
    {
        var builder = CanonicalAvailability.For(DeviceType.MediaPlayer)
            .Toggle(IsOnKey, controllable: true)
            .Enum(StateKey, controllable: false, ReportedStates)
            .Enum(CommandKey, controllable: true, MediaPlayerCommandTokens.All);
        if (tv.Apps.Count > 0) builder.OpenEnum(SourceKey, controllable: true, Sources(tv));
        if (shape.HasVolume)
            builder.Number(VolumeKey, controllable: true, min: 0, max: 100, step: 1).Toggle(IsMutedKey, controllable: true);
        return builder.Build();
    }

    public static MediaPlayerDevice Canonical(AndroidTvRemoteSettings tv, TvState state)
    {
        var on = state.IsOn is true;
        var builder = CanonicalDeviceBuilder.MediaPlayer(Guid.Empty, tv.DeviceId, tv.Name).Online(true)
            .WithState(on ? MediaPlayerStateTokens.On : MediaPlayerStateTokens.Off);
        if (on && state.HasVolume) builder.WithVolumePercent(PercentOf(state)).WithIsMuted(state.IsMuted);
        if (on && state.App is { } app)
        {
            builder.WithSource(tv.Apps.FirstOrDefault(known => known.Package == app)?.Name)
                .AddUnmapped(new CanonicalUnmappedProperty(AppIdKey, UnmappedPropertyValueType.String, app, AppIdName));
        }

        builder.AddUnmapped(AndroidTvRemoteRawCommand.Properties);
        return builder.Build() with { IsOn = state.IsOn };
    }

    private static int PercentOf(TvState state) =>
        (int)Math.Round(Math.Min(state.Level, state.MaxLevel) * 100.0 / state.MaxLevel, MidpointRounding.AwayFromZero);

    private static string[] Sources(AndroidTvRemoteSettings tv) => [.. tv.Apps.Select(app => app.Name)];
}
