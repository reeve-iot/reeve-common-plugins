using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Commands;

namespace Reeve.Plugins.Cast;

internal sealed record CastWireCommand(string Namespace, string Json);

internal sealed class CastAppCatalog(IReadOnlyDictionary<string, string> displayNameToAppId)
{
    public bool TryResolve(string source, out string appId)
    {
        if (displayNameToAppId.TryGetValue(source, out var id))
        {
            appId = id;
            return true;
        }

        var canonical = displayNameToAppId.Values.FirstOrDefault(v => StringComparer.OrdinalIgnoreCase.Equals(v, source));
        if (canonical is not null)
        {
            appId = canonical;
            return true;
        }

        appId = source;
        return false;
    }
}

internal static class CastCommandTranslator
{
    public static CastWireCommand Translate(
        DeviceCommand command, CastAppCatalog apps, int? mediaSessionId = null, int requestId = 1)
    {
        var reader = new DeviceCommandReader(command);

        if (reader.GetTokenWire("mediaplayer.command", CastCanonicalMaps.CommandType) is { } wireType)
            return mediaSessionId is { } txId
                ? new CastWireCommand(CastNamespaces.Media,
                    new JsonObject { ["type"] = wireType, ["mediaSessionId"] = txId, ["requestId"] = requestId }.ToJsonString())
                : throw NoMediaSession(wireType);

        if (reader.GetNumber("mediaplayer.volume") is { } pct)
        {
            var level = Math.Clamp(pct, 0d, 100d) / 100d;
            return new CastWireCommand(
                CastNamespaces.Receiver,
                new JsonObject { ["type"] = "SET_VOLUME", ["requestId"] = requestId, ["volume"] = new JsonObject { ["level"] = level } }.ToJsonString());
        }

        if (reader.GetToggle("mediaplayer.isMuted") is { } muted)
            return new CastWireCommand(
                CastNamespaces.Receiver,
                new JsonObject { ["type"] = "SET_VOLUME", ["requestId"] = requestId, ["volume"] = new JsonObject { ["muted"] = muted } }.ToJsonString());

        if (reader.GetNumber("mediaplayer.position") is { } seconds)
            return mediaSessionId is { } seekSession
                ? new CastWireCommand(CastNamespaces.Media,
                    new JsonObject { ["type"] = "SEEK", ["currentTime"] = seconds, ["mediaSessionId"] = seekSession, ["requestId"] = requestId }.ToJsonString())
                : throw NoMediaSession("SEEK");

        if (reader.GetOpenEnumText("mediaplayer.source") is { } source)
        {
            return apps.TryResolve(source, out var appId)
                ? new CastWireCommand(
                    CastNamespaces.Receiver,
                    new JsonObject { ["type"] = "LAUNCH", ["appId"] = appId, ["requestId"] = requestId }.ToJsonString())
                : throw new InvalidOperationException(
                    $"The Cast device has not reported an app named '{source}', so it cannot be launched.");
        }

        throw new InvalidOperationException("The command carries no value a Cast device accepts.");
    }

    private static InvalidOperationException NoMediaSession(string wireType) =>
        new($"The Cast device has no active media session, so the {wireType} command cannot be sent.");
}
