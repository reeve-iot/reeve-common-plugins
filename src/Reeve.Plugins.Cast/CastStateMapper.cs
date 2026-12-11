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
        if (!TryParseReceiver(receiverJson, out var receiver))
            return null;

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

        ApplyVolume(builder, status);
        ApplyRunningApp(builder, unmapped, runningApp);
        var playerState = ApplyMediaStatus(builder, unmapped, mediaStatusJson);

        builder.WithState(MapState(runningApp, playerState));
        builder.AddUnmapped(unmapped);
        return builder.Build();
    }

    private static bool TryParseReceiver(string receiverJson, out JsonElement receiver)
    {
        try
        {
            using var doc = JsonDocument.Parse(receiverJson);
            receiver = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            receiver = default;
            return false;
        }
    }

    private static bool TryGetOfKind(JsonElement parent, string name, JsonValueKind kind, out JsonElement value) =>
        parent.TryGetProperty(name, out value) && value.ValueKind == kind;

    private static void ApplyVolume(MediaPlayerDeviceBuilder builder, JsonElement status)
    {
        if (status.ValueKind != JsonValueKind.Object
            || !TryGetOfKind(status, "volume", JsonValueKind.Object, out var vol))
            return;

        if (TryGetOfKind(vol, "level", JsonValueKind.Number, out var lvl))
            builder.WithVolumePercent((int)Math.Round(lvl.GetDouble() * 100, MidpointRounding.AwayFromZero));

        if (vol.TryGetProperty("muted", out var muted)
            && muted.ValueKind is JsonValueKind.True or JsonValueKind.False)
            builder.WithIsMuted(muted.GetBoolean());
    }

    private static void ApplyRunningApp(
        MediaPlayerDeviceBuilder builder,
        List<CanonicalUnmappedProperty> unmapped,
        JsonElement? runningApp)
    {
        if (runningApp is not { } app)
            return;

        var appId = app.TryGetProperty("appId", out var aid) ? aid.GetString() : null;
        var display = app.TryGetProperty("displayName", out var dn) ? dn.GetString() : null;
        builder.WithSource(display ?? appId);

        AddUnmapped(unmapped, "appId", app, "appId");
        AddUnmapped(unmapped, "transportId", app, "transportId");
        AddUnmapped(unmapped, "sessionId", app, "sessionId");
    }

    private static string? ApplyMediaStatus(
        MediaPlayerDeviceBuilder builder,
        List<CanonicalUnmappedProperty> unmapped,
        string? mediaStatusJson)
    {
        if (mediaStatusJson is null)
            return null;

        try
        {
            using var md = JsonDocument.Parse(mediaStatusJson);
            var entry = FirstMediaEntry(md.RootElement);
            return entry is { } e ? ApplyMediaEntry(builder, unmapped, e) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement? FirstMediaEntry(JsonElement root) =>
        root.TryGetProperty("status", out var ms)
        && ms.ValueKind == JsonValueKind.Array
        && ms.GetArrayLength() > 0
            ? ms[0]
            : null;

    private static string? ApplyMediaEntry(
        MediaPlayerDeviceBuilder builder,
        List<CanonicalUnmappedProperty> unmapped,
        JsonElement entry)
    {
        var playerState = entry.TryGetProperty("playerState", out var psv) ? psv.GetString() : null;

        if (TryGetOfKind(entry, "currentTime", JsonValueKind.Number, out var ct))
            builder.WithPosition(ct.GetDouble());

        if (TryGetOfKind(entry, "media", JsonValueKind.Object, out var m))
            ApplyMedia(builder, unmapped, m);

        AddUnmapped(unmapped, "mediaSessionId", entry, "mediaSessionId");
        AddUnmapped(unmapped, "idleReason", entry, "idleReason");
        return playerState;
    }

    private static void ApplyMedia(
        MediaPlayerDeviceBuilder builder,
        List<CanonicalUnmappedProperty> unmapped,
        JsonElement media)
    {
        if (TryGetOfKind(media, "duration", JsonValueKind.Number, out var dur))
            builder.WithDuration(dur.GetDouble());

        if (TryGetOfKind(media, "metadata", JsonValueKind.Object, out var meta))
        {
            builder.WithMediaTitle(meta.TryGetProperty("title", out var t) ? t.GetString() : null);
            builder.WithMediaArtist(
                (meta.TryGetProperty("artist", out var ar) ? ar.GetString() : null)
                ?? (meta.TryGetProperty("subtitle", out var sub) ? sub.GetString() : null));
        }

        AddUnmapped(unmapped, "contentId", media, "contentId");
        AddUnmapped(unmapped, "contentType", media, "contentType");
        AddUnmapped(unmapped, "streamType", media, "streamType");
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
