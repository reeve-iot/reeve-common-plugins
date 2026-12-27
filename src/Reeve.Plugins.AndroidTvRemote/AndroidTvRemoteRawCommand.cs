using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.AndroidTvRemote;

internal sealed record AndroidTvRemoteRawCommand(Func<AndroidTvRemoteCommands, CancellationToken, Task> RunAsync)
{
    public const string SendKey = "sendKey";
    public const string Launch = "launch";

    private const int MostKeys = 32;

    public static AndroidTvRemoteRawCommand Parse(string commandName, string payloadJson, IReadOnlyList<TvApp> apps) => commandName switch
    {
        SendKey => ParseKeys(Payload(commandName, payloadJson)),
        Launch => ParseLaunch(Payload(commandName, payloadJson), apps),
        _ => throw new NotSupportedException($"The Android TV plugin takes the raw commands {SendKey} and {Launch} only."),
    };

    private static JsonObject Payload(string commandName, string payloadJson)
    {
        try
        {
            if (JsonNode.Parse(payloadJson, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) is JsonObject payload)
                return payload;
        }
        catch (JsonException)
        {
        }

        throw new InvalidOperationException($"The payload of {commandName} has to be a JSON object.");
    }

    private static AndroidTvRemoteRawCommand ParseKeys(JsonObject payload)
    {
        var names = payload["keys"] is JsonArray many ? many.Select(Text).ToArray() : [Text(payload["key"])];
        if (names.Length is 0 or > MostKeys || Array.Exists(names, name => name is null || !AndroidTvRemoteKeys.ByName.ContainsKey(name)))
            throw new InvalidOperationException(
                $"The payload of {SendKey} names one key in \"key\" or up to {MostKeys} in \"keys\": {string.Join(", ", AndroidTvRemoteKeys.ByName.Keys)}.");
        var hold = payload["hold"] is JsonValue flag && flag.TryGetValue<bool>(out var held) && held;
        if (hold && names.Length > 1) throw new InvalidOperationException("Only a single key can be held.");
        var keys = names.Select(name => AndroidTvRemoteKeys.ByName[name!]).ToArray();
        return new AndroidTvRemoteRawCommand((commands, ct) => commands.PressAsync(keys, hold, ct));
    }

    private static AndroidTvRemoteRawCommand ParseLaunch(JsonObject payload, IReadOnlyList<TvApp> apps)
    {
        var text = Text(payload["app"]) ?? "";
        var app = apps.FirstOrDefault(known => known.Name == text)
            ?? apps.FirstOrDefault(known => known.Package == text)
            ?? (TvApp.IsPackage(text) ? new TvApp(text, text, null) : TvApp.IsLink(text) ? new TvApp(text, null, text) : null)
            ?? throw new InvalidOperationException(
                $"The payload of {Launch} names an app of the configuration, a package or a link in \"app\", such as {{\"app\":\"com.google.android.youtube.tv\"}}.");
        return new AndroidTvRemoteRawCommand((commands, ct) => commands.LaunchAsync(app, ct));
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
