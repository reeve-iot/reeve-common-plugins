using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.SamsungTv;

internal sealed record SamsungTvApp(string Name, string AppId);

internal sealed record SamsungTvDeviceInfo(
    string? Id, string? Name, string? ModelName, string? WifiMac, string? PowerState, bool FrameTvSupport, bool TokenAuthSupport = false)
{
    public bool IsOn => string.Equals(PowerState, "on", StringComparison.OrdinalIgnoreCase);

    public bool NeedsEncryptedPairing => ModelName is { Length: > 4 } model && model[4] is 'H' or 'J';
}

internal enum SamsungTvEventKind { Connected, Unauthorized, TimedOut, InstalledApps, Error, Other }

internal sealed record SamsungTvEvent(
    SamsungTvEventKind Kind, string Name, string? Token = null, IReadOnlyList<SamsungTvApp>? Apps = null, string? Message = null);

internal static class SamsungTvProtocol
{
    public const string ClientName = "Reeve";
    public const string Click = "Click";
    public const string Press = "Press";
    public const string Release = "Release";

    private static readonly System.Buffers.SearchValues<char> KeyCharacters =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_");

    private const string LaunchAction = "DEEP_LINK";

    private static readonly JsonDocumentOptions StrictJson = new() { AllowDuplicateProperties = false };

    public static Uri DeviceInfoUri(string host, int port) =>
        new UriBuilder(Uri.UriSchemeHttp, host, port, "/api/v2/").Uri;

    public static Uri ChannelUri(string host, int port, bool tls, string? token)
    {
        var query = "name=" + Uri.EscapeDataString(Convert.ToBase64String(Encoding.UTF8.GetBytes(ClientName)));
        if (!string.IsNullOrEmpty(token)) query += "&token=" + Uri.EscapeDataString(token);
        var scheme = tls ? Uri.UriSchemeWss : Uri.UriSchemeWs;
        return new UriBuilder(scheme, host, port, "/api/v2/channels/samsung.remote.control") { Query = query }.Uri;
    }

    public static bool IsKey(string? key) =>
        key is { Length: > 4 and <= 64 } && key.StartsWith("KEY_", StringComparison.Ordinal)
        && !key.AsSpan(4).ContainsAnyExcept(KeyCharacters);

    public static string Key(string command, string key) =>
        new JsonObject
        {
            ["method"] = "ms.remote.control",
            ["params"] = new JsonObject
            {
                ["Cmd"] = command,
                ["DataOfCmd"] = key,
                ["Option"] = "false",
                ["TypeOfRemote"] = "SendRemoteKey",
            },
        }.ToJsonString();

    public static string InstalledApps() =>
        new JsonObject
        {
            ["method"] = "ms.channel.emit",
            ["params"] = new JsonObject { ["event"] = "ed.installedApp.get", ["to"] = "host" },
        }.ToJsonString();

    public static string LaunchApp(SamsungTvApp app) =>
        new JsonObject
        {
            ["method"] = "ms.channel.emit",
            ["params"] = new JsonObject
            {
                ["event"] = "ed.apps.launch",
                ["to"] = "host",
                ["data"] = new JsonObject
                {
                    ["action_type"] = LaunchAction,
                    ["appId"] = app.AppId,
                    ["metaTag"] = "",
                },
            },
        }.ToJsonString();

    public static SamsungTvDeviceInfo? ParseDeviceInfo(string json)
    {
        if (TryParseObject(json) is not { } root || root["device"] is not JsonObject device) return null;
        return new SamsungTvDeviceInfo(
            Identifier(device["id"]) ?? Identifier(device["duid"]) ?? Identifier(root["id"]),
            Text(device["name"]) ?? Text(root["name"]),
            Text(device["modelName"]),
            Text(device["wifiMac"]),
            Text(device["PowerState"]),
            IsTrue(device["FrameTVSupport"]),
            IsTrue(device["TokenAuthSupport"]));
    }

    private static string? Identifier(JsonNode? node) =>
        Text(node) is { } id && id.Replace("uuid:", "", StringComparison.OrdinalIgnoreCase).AsSpan().ContainsAnyExcept('0', '-') ? id : null;

    private static bool IsTrue(JsonNode? node) => string.Equals(Text(node), "true", StringComparison.OrdinalIgnoreCase);

    public static SamsungTvEvent? ParseEvent(string json)
    {
        if (TryParseObject(json) is not { } root || Text(root["event"]) is not { } name) return null;
        var data = root["data"];
        return name switch
        {
            "ms.channel.connect" => new SamsungTvEvent(SamsungTvEventKind.Connected, name, Token: Text((data as JsonObject)?["token"])),
            "ms.channel.unauthorized" => new SamsungTvEvent(SamsungTvEventKind.Unauthorized, name),
            "ms.channel.timeOut" => new SamsungTvEvent(SamsungTvEventKind.TimedOut, name),
            "ed.installedApp.get" => new SamsungTvEvent(SamsungTvEventKind.InstalledApps, name, Apps: Apps((data as JsonObject)?["data"])),
            "ms.error" => new SamsungTvEvent(SamsungTvEventKind.Error, name, Message: Text((data as JsonObject)?["message"])),
            _ => new SamsungTvEvent(SamsungTvEventKind.Other, name),
        };
    }

    private static List<SamsungTvApp> Apps(JsonNode? list)
    {
        if (list is not JsonArray array) return [];
        var apps = new List<SamsungTvApp>();
        foreach (var item in array)
        {
            if (item is not JsonObject app || Text(app["name"]) is not { } name || Text(app["appId"]) is not { } id) continue;
            apps.Add(new SamsungTvApp(name, id));
        }
        return apps;
    }

    private static JsonObject? TryParseObject(string json)
    {
        try
        {
            return JsonNode.Parse(json, documentOptions: StrictJson) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() is JsonValueKind.String or JsonValueKind.Number
            && value.ToString() is { } text && !string.IsNullOrWhiteSpace(text)
            ? text
            : null;
}
