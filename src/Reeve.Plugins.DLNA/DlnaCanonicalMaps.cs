using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Commands;
using Reeve.PluginAuthoring.Values;

namespace Reeve.Plugins.DLNA;

internal static class DlnaCanonicalMaps
{
    public static readonly ValueMap<string> TransportState = EnumTokenMap
        .Validated(MediaPlayerStateTokens.All)
        .Map("PLAYING", MediaPlayerStateTokens.Playing)
        .Map("PAUSED_PLAYBACK", MediaPlayerStateTokens.Paused)
        .Map("PAUSED_RECORDING", MediaPlayerStateTokens.Paused)
        .Map("STOPPED", MediaPlayerStateTokens.Idle)
        .Map("TRANSITIONING", MediaPlayerStateTokens.Buffering)
        .Map("NO_MEDIA_PRESENT", MediaPlayerStateTokens.Idle)
        .Build();

    public static readonly WireMap<string> CommandAction = WireMap.Tokens(MediaPlayerCommandTokens.All)
        .Map(MediaPlayerCommandTokens.Play, "Play")
        .Map(MediaPlayerCommandTokens.Pause, "Pause")
        .Map(MediaPlayerCommandTokens.Stop, "Stop")
        .Map(MediaPlayerCommandTokens.Next, "Next")
        .Map(MediaPlayerCommandTokens.Previous, "Previous")
        .Build();
}
