using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.AndroidTvRemote;

internal sealed record AndroidTvRemoteRawCommand(Func<AndroidTvRemoteCommands, CancellationToken, Task> RunAsync)
{
    public const string SendKey = "sendKey";
    public const string Launch = "launch";

    private const string Composite = "composite";
    private const int MostKeys = 32;
    private const int MostNamedKeys = 3;
    private const int LongestQuotedKey = 40;
    private const string WhereTheKeysAre = "The keys are the allowed values of the property and are listed in the README.";

    private sealed record Definition(
        string ValueField,
        CanonicalUnmappedProperty Property,
        Func<JsonObject, IReadOnlyList<TvApp>, AndroidTvRemoteRawCommand> Parse);

    private static readonly Dictionary<string, Definition> Definitions = new(StringComparer.Ordinal)
    {
        [SendKey] = new(
            "key",
            new(SendKey, UnmappedPropertyValueType.Enum, null, "Press a remote key", [.. AndroidTvRemoteKeys.ByName.Keys], Writable: true),
            (payload, _) => ParseKeys(payload)),
        [Launch] = new(
            "app",
            new(Launch, UnmappedPropertyValueType.String, null, "Open an app or a link", Writable: true,
                Description: "An app of the configuration, a package or a link."),
            ParseLaunch),
    };

    public static IEnumerable<CanonicalUnmappedProperty> Properties => Definitions.Values.Select(definition => definition.Property);

    public static AndroidTvRemoteRawCommand Parse(string commandName, string payloadJson, IReadOnlyList<TvApp> apps) => commandName switch
    {
        _ when Definitions.TryGetValue(commandName, out var definition) =>
            definition.Parse(Payload(commandName, definition.ValueField, payloadJson), apps),
        Composite => throw new NotSupportedException(
            $"The Android TV plugin takes one raw property at a time: send each of {string.Join(", ", Definitions.Keys)} on its own."),
        _ => throw new NotSupportedException($"The Android TV plugin takes the raw commands {SendKey} and {Launch} only."),
    };

    private static JsonObject Payload(string commandName, string valueField, string payloadJson)
    {
        try
        {
            var payload = JsonNode.Parse(payloadJson, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject;
            switch (payload?[commandName])
            {
                case JsonObject detailed:
                    return detailed;
                case JsonValue plain:
                    return new JsonObject { [valueField] = plain.DeepClone() };
            }
        }
        catch (JsonException)
        {
        }

        throw new InvalidOperationException($"The payload of {commandName} is {{\"{commandName}\": …}} with a value or an object.");
    }

    private static AndroidTvRemoteRawCommand ParseKeys(JsonObject payload)
    {
        var names = payload["keys"] is JsonArray many ? many.Select(Text).ToArray() : [Text(payload["key"])];
        if (WrongKeys(names) is { } wrong) throw new InvalidOperationException(wrong);
        var hold = payload["hold"] is JsonValue flag && flag.TryGetValue<bool>(out var held) && held;
        if (hold && names.Length > 1) throw new InvalidOperationException("Only a single key can be held.");
        var keys = names.Select(name => AndroidTvRemoteKeys.ByName[name!]).ToArray();
        return new AndroidTvRemoteRawCommand((commands, ct) => commands.PressAsync(keys, hold, ct));
    }

    private static string? WrongKeys(string?[] names)
    {
        var unknown = names.OfType<string>()
            .Where(name => !string.IsNullOrWhiteSpace(name) && !AndroidTvRemoteKeys.ByName.ContainsKey(name))
            .ToList();
        return names.Length switch
        {
            > MostKeys => $"{SendKey} takes at most {MostKeys} keys at once.",
            _ when unknown.Count > 0 => UnknownKeys(unknown),
            0 => NoKeyName(),
            _ when Array.Exists(names, string.IsNullOrWhiteSpace) => NoKeyName(),
            _ => null,
        };
    }

    private static string NoKeyName() =>
        $"{SendKey} needs a key name as text, alone, in \"key\", or up to {MostKeys} of them in \"keys\". {WhereTheKeysAre}";

    private static string UnknownKeys(List<string> unknown)
    {
        var named = string.Join(", ", unknown.Take(MostNamedKeys).Select(name => $"'{RefusalText.Clean(name, LongestQuotedKey)}'"));
        var rest = unknown.Count > MostNamedKeys ? $" and {unknown.Count - MostNamedKeys} more" : "";
        return $"Not a key of {SendKey}: {named}{rest}. {WhereTheKeysAre}";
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
