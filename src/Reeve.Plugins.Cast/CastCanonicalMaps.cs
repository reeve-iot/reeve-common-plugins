using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Commands;
using Reeve.PluginAuthoring.Values;

namespace Reeve.Plugins.Cast;

internal static class CastCanonicalMaps
{
    public static readonly ValueMap<string> PlayerState = EnumTokenMap
        .Validated(MediaPlayerStateTokens.All)
        .Map("PLAYING", MediaPlayerStateTokens.Playing)
        .Map("PAUSED", MediaPlayerStateTokens.Paused)
        .Map("BUFFERING", MediaPlayerStateTokens.Buffering)
        .Map("IDLE", MediaPlayerStateTokens.Idle)
        .Build();

    public static readonly WireMap<string> CommandType = WireMap.Tokens(MediaPlayerCommandTokens.All)
        .Map(MediaPlayerCommandTokens.Play, "PLAY")
        .Map(MediaPlayerCommandTokens.Pause, "PAUSE")
        .Map(MediaPlayerCommandTokens.Stop, "STOP")
        .Map(MediaPlayerCommandTokens.Next, "QUEUE_NEXT")
        .Map(MediaPlayerCommandTokens.Previous, "QUEUE_PREV")
        .Build();
}
