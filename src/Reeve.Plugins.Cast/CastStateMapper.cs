using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Building;

namespace Reeve.Plugins.Cast;

internal static class CastStateMapper
{
    public static MediaPlayerDevice? Map(
        Guid id,
        string sourceId,
        string friendlyName,
        string receiverJson,
        string? mediaStatusJson)
    {
        JsonElement receiver;
        try
        {
            using var doc = JsonDocument.Parse(receiverJson);
            receiver = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }

        var status = receiver.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.Object
            ? s
            : default;

        var apps = status.ValueKind == JsonValueKind.Object
            && status.TryGetProperty("applications", out var a)
            && a.ValueKind == JsonValueKind.Array
                ? a
                : default;

        JsonElement? runningApp = FirstRealApp(apps);

        var builder = CanonicalDeviceBuilder.MediaPlayer(id, sourceId, friendlyName).Online(true);
        var unmapped = new List<CanonicalUnmappedProperty>();

        if (status.ValueKind == JsonValueKind.Object
            && status.TryGetProperty("volume", out var vol)
            && vol.ValueKind == JsonValueKind.Object)
        {
            if (vol.TryGetProperty("level", out var lvl) && lvl.ValueKind == JsonValueKind.Number)
                builder.WithVolumePercent((int)Math.Round(lvl.GetDouble() * 100, MidpointRounding.AwayFromZero));

            if (vol.TryGetProperty("muted", out var muted)
                && muted.ValueKind is JsonValueKind.True or JsonValueKind.False)
                builder.WithIsMuted(muted.GetBoolean());
        }

        if (runningApp is { } app)
        {
            var appId = app.TryGetProperty("appId", out var aid) ? aid.GetString() : null;
            var display = app.TryGetProperty("displayName", out var dn) ? dn.GetString() : null;
            builder.WithSource(display ?? appId);

            AddUnmapped(unmapped, "appId", app, "appId");
            AddUnmapped(unmapped, "transportId", app, "transportId");
            AddUnmapped(unmapped, "sessionId", app, "sessionId");
        }

        string? playerState = null;
        if (mediaStatusJson is not null)
        {
            try
            {
                using var md = JsonDocument.Parse(mediaStatusJson);
                var arr = md.RootElement.TryGetProperty("status", out var ms)
                    && ms.ValueKind == JsonValueKind.Array
                    && ms.GetArrayLength() > 0
                        ? ms[0]
                        : (JsonElement?)null;

                if (arr is { } entry)
                {
                    playerState = entry.TryGetProperty("playerState", out var psv) ? psv.GetString() : null;

                    if (entry.TryGetProperty("currentTime", out var ct) && ct.ValueKind == JsonValueKind.Number)
                        builder.WithPosition(ct.GetDouble());

                    if (entry.TryGetProperty("media", out var m) && m.ValueKind == JsonValueKind.Object)
                    {
                        if (m.TryGetProperty("duration", out var dur) && dur.ValueKind == JsonValueKind.Number)
                            builder.WithDuration(dur.GetDouble());

                        if (m.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object)
                        {
                            builder.WithMediaTitle(
                                meta.TryGetProperty("title", out var t) ? t.GetString() : null);
                            builder.WithMediaArtist(
                                (meta.TryGetProperty("artist", out var ar) ? ar.GetString() : null)
                                ?? (meta.TryGetProperty("subtitle", out var sub) ? sub.GetString() : null));
                        }

                        AddUnmapped(unmapped, "contentId", m, "contentId");
                        AddUnmapped(unmapped, "contentType", m, "contentType");
                        AddUnmapped(unmapped, "streamType", m, "streamType");
                    }

                    AddUnmapped(unmapped, "mediaSessionId", entry, "mediaSessionId");
                    AddUnmapped(unmapped, "idleReason", entry, "idleReason");
                }
            }
            catch (JsonException)
            {
            }
        }

        builder.WithState(MapState(runningApp, playerState));
        builder.AddUnmapped(unmapped);
        return builder.Build();
    }

    private static string MapState(JsonElement? runningApp, string? playerState)
    {
        if (runningApp is null) return MediaPlayerStateTokens.Standby;
        if (playerState is null) return MediaPlayerStateTokens.Idle;
        return CastCanonicalMaps.PlayerState.MapOrDefault(playerState, MediaPlayerStateTokens.On);
    }

    internal static bool IsIdleScreen(JsonElement app) =>
        app.ValueKind == JsonValueKind.Object
        && app.TryGetProperty("isIdleScreen", out var iis)
        && iis.ValueKind == JsonValueKind.True;

    private static JsonElement? FirstRealApp(JsonElement apps)
    {
        if (apps.ValueKind != JsonValueKind.Array) return null;
        foreach (var app in apps.EnumerateArray())
            if (!IsIdleScreen(app))
                return app;
        return null;
    }

    private static void AddUnmapped(
        List<CanonicalUnmappedProperty> sink,
        string key,
        JsonElement parent,
        string prop)
    {
        if (parent.ValueKind == JsonValueKind.Object
            && parent.TryGetProperty(prop, out var v)
            && v.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
        {
            sink.Add(new CanonicalUnmappedProperty(key, ToValueType(v), v.ToString()));
        }
    }

    private static UnmappedPropertyValueType ToValueType(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number => UnmappedPropertyValueType.Number,
        JsonValueKind.True or JsonValueKind.False => UnmappedPropertyValueType.Boolean,
        JsonValueKind.Object or JsonValueKind.Array => UnmappedPropertyValueType.Json,
        _ => UnmappedPropertyValueType.String,
    };
}
