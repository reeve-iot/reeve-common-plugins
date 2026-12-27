using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using Reeve.PluginAuthoring.Commands;

namespace Reeve.Plugins.SamsungTv;

internal sealed record SamsungTvState(bool IsOn, int? VolumePercent, bool? Muted);

internal static class SamsungTvDeviceModel
{
    public const string IsOnKey = "mediaplayer.isOn";
    public const string StateKey = "mediaplayer.state";
    public const string VolumeKey = "mediaplayer.volume";
    public const string IsMutedKey = "mediaplayer.isMuted";
    public const string SourceKey = "mediaplayer.source";
    public const string CommandKey = "mediaplayer.command";

    public static readonly IReadOnlyDictionary<string, string> KeySources = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["TV"] = "KEY_TV",
        ["HDMI"] = "KEY_HDMI",
    };

    public static readonly WireMap<string> CommandKeys = WireMap.Tokens(MediaPlayerCommandTokens.All)
        .Map(MediaPlayerCommandTokens.Play, "KEY_PLAY")
        .Map(MediaPlayerCommandTokens.Pause, "KEY_PAUSE")
        .Map(MediaPlayerCommandTokens.Stop, "KEY_STOP")
        .Map(MediaPlayerCommandTokens.Next, "KEY_CHUP")
        .Map(MediaPlayerCommandTokens.Previous, "KEY_CHDOWN")
        .Build();

    private const string SendKeyName = "Press a remote control key";

    private static readonly string[] ReportedStates = [MediaPlayerStateTokens.On, MediaPlayerStateTokens.Off];

    public static IReadOnlyList<string> Sources(IReadOnlyList<SamsungTvApp>? apps) =>
        [.. KeySources.Keys, .. (apps ?? []).Select(a => a.Name).Where(n => !KeySources.ContainsKey(n)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    public static DiscoveredMediaPlayerDevice Discovered(
        string sourceId, string name, IReadOnlyList<string> sources, bool hasVolume) => new(
        sourceId, name, SourceTopic: null,
        State: new DiscoveredEnumFeature("state", "State", IsControllable: false, ReportedStates),
        Volume: hasVolume
            ? new DiscoveredNumericFeature("volume", "Volume", IsControllable: true, MinValue: 0, MaxValue: 100, Step: 1)
            : null,
        IsMuted: hasVolume ? new DiscoveredToggleFeature("isMuted", "Muted", IsControllable: true) : null,
        Source: new DiscoveredEnumFeature("source", "Source", IsControllable: true, sources),
        Command: new DiscoveredEnumFeature("command", "Command", IsControllable: true, MediaPlayerCommandTokens.All),
        UnmappedProperties:
        [
            new DiscoveredUnmappedProperty(
                SamsungTvPlugin.SendKeyCommand, SendKeyName, IsControllable: true, nameof(UnmappedPropertyValueType.String)),
        ])
    {
        IsOn = new DiscoveredToggleFeature("isOn", "Power", IsControllable: true),
    };

    public static CapabilityAvailabilityDescriptor Descriptor(IReadOnlyList<string> sources, bool hasVolume)
    {
        var builder = CanonicalAvailability.For(DeviceType.MediaPlayer)
            .Toggle(IsOnKey, controllable: true)
            .Enum(StateKey, controllable: false, ReportedStates)
            .OpenEnum(SourceKey, controllable: true, sources)
            .Enum(CommandKey, controllable: true, MediaPlayerCommandTokens.All);
        if (hasVolume)
        {
            builder.Number(VolumeKey, controllable: true, min: 0, max: 100, step: 1)
                .Toggle(IsMutedKey, controllable: true);
        }
        return builder.Build();
    }

    public static MediaPlayerDevice Canonical(string sourceId, string name, SamsungTvState state)
    {
        var builder = CanonicalDeviceBuilder.MediaPlayer(Guid.Empty, sourceId, name).Online(true)
            .WithState(state.IsOn ? MediaPlayerStateTokens.On : MediaPlayerStateTokens.Off);
        if (state.IsOn)
            builder.WithVolumePercent(state.VolumePercent).WithIsMuted(state.Muted);
        builder.AddUnmapped(
        [
            new CanonicalUnmappedProperty(
                SamsungTvPlugin.SendKeyCommand, UnmappedPropertyValueType.String, null, SendKeyName,
                Writable: true, Description: "A key such as KEY_HOME."),
        ]);
        return builder.Build() with { IsOn = state.IsOn };
    }
}
