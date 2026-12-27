using System.Text.Json;
using System.Text.Json.Nodes;
using AppleTvControlLibrary.Protocol;
using Reeve.Plugins.AppleTv.Links;

namespace Reeve.Plugins.AppleTv;

internal sealed record AppleTvRawCommand(bool NeedsNowPlaying, Func<AppleTvSession, CancellationToken, Task> RunAsync)
{
    public const string SendKey = "sendKey";
    public const string Skip = "skip";
    public const string Launch = "launch";
    public const string SetText = "setText";
    public const string AppendText = "appendText";
    public const string SetShuffle = "setShuffle";
    public const string SetRepeat = "setRepeat";

    internal const string NoTextField = "No text field on the Apple TV has the focus, so no text was entered.";

    private const int LongestText = 2048;
    private const double CompanionSkipSeconds = 10;

    private static readonly TimeSpan HoldTime = TimeSpan.FromSeconds(1);

    private static readonly Dictionary<string, HidCommand> Keys = new(StringComparer.Ordinal)
    {
        ["up"] = HidCommand.Up,
        ["down"] = HidCommand.Down,
        ["left"] = HidCommand.Left,
        ["right"] = HidCommand.Right,
        ["select"] = HidCommand.Select,
        ["menu"] = HidCommand.Menu,
        ["home"] = HidCommand.Home,
        ["playPause"] = HidCommand.PlayPause,
        ["volumeUp"] = HidCommand.VolumeUp,
        ["volumeDown"] = HidCommand.VolumeDown,
        ["channelUp"] = HidCommand.ChannelIncrement,
        ["channelDown"] = HidCommand.ChannelDecrement,
        ["guide"] = HidCommand.Guide,
        ["screensaver"] = HidCommand.Screensaver,
        ["controlCenter"] = HidCommand.PageDown,
    };

    public static AppleTvRawCommand Parse(string commandName, string payloadJson) => commandName switch
    {
        SendKey => ParseKey(Payload(commandName, payloadJson)),
        Skip => ParseSkip(Payload(commandName, payloadJson)),
        Launch => ParseLaunch(Payload(commandName, payloadJson)),
        SetText => ParseText(Payload(commandName, payloadJson), replace: true),
        AppendText => ParseText(Payload(commandName, payloadJson), replace: false),
        SetShuffle => ParseShuffle(Payload(commandName, payloadJson)),
        SetRepeat => ParseRepeat(Payload(commandName, payloadJson)),
        _ => throw new NotSupportedException(
            $"The Apple TV plugin takes the raw commands {SendKey}, {Skip}, {Launch}, {SetText}, {AppendText}, {SetShuffle} and {SetRepeat} only."),
    };

    private static JsonObject Payload(string commandName, string payloadJson)
    {
        try
        {
            if (JsonNode.Parse(payloadJson) is JsonObject payload) return payload;
        }
        catch (JsonException)
        {
        }

        throw new InvalidOperationException($"The payload of {commandName} has to be a JSON object.");
    }

    private static AppleTvRawCommand ParseKey(JsonObject payload)
    {
        if (Text(payload, "key") is not { } name || !Keys.TryGetValue(name, out var key))
            throw new InvalidOperationException($"The payload of {SendKey} names one of these keys in \"key\": {string.Join(", ", Keys.Keys)}.");
        var hold = Flag(payload, "hold") is true ? HoldTime : TimeSpan.Zero;
        return new AppleTvRawCommand(false, (session, ct) => session.Companion.PressAsync(key, hold, ct));
    }

    private static AppleTvRawCommand ParseSkip(JsonObject payload)
    {
        var forward = Text(payload, "direction") switch
        {
            "forward" => true,
            "backward" => false,
            _ => throw new InvalidOperationException($"The payload of {Skip} is {{\"direction\":\"forward\"}} or {{\"direction\":\"backward\"}}."),
        };
        return new AppleTvRawCommand(false, (session, ct) => session.NowPlaying is { } link
            ? link.SkipAsync(forward, ct)
            : session.Companion.SkipAsync(forward ? CompanionSkipSeconds : -CompanionSkipSeconds, ct));
    }

    private static AppleTvRawCommand ParseLaunch(JsonObject payload)
    {
        if (Text(payload, "app") is not { Length: > 0 and <= LongestText } app)
            throw new InvalidOperationException(
                $"The payload of {Launch} names a bundle identifier or a URL in \"app\", such as {{\"app\":\"com.apple.TVMusic\"}}.");
        return new AppleTvRawCommand(false, (session, ct) => session.Companion.LaunchAsync(app, ct));
    }

    private static AppleTvRawCommand ParseText(JsonObject payload, bool replace)
    {
        if (Text(payload, "text") is not { Length: <= LongestText } text)
            throw new InvalidOperationException($"The payload carries the text in \"text\", at most {LongestText} characters.");
        return new AppleTvRawCommand(false, async (session, ct) =>
        {
            if (session.Companion.KeyboardFocused is not true || !await session.Companion.EnterTextAsync(text, replace, ct).ConfigureAwait(false))
                throw new InvalidOperationException(NoTextField);
        });
    }

    private static AppleTvRawCommand ParseShuffle(JsonObject payload)
    {
        if (Flag(payload, "shuffle") is not { } shuffle)
            throw new InvalidOperationException($"The payload of {SetShuffle} is {{\"shuffle\":true}} or {{\"shuffle\":false}}.");
        return new AppleTvRawCommand(true, (session, ct) => session.NowPlaying!.SetShuffleAsync(shuffle, ct));
    }

    private static AppleTvRawCommand ParseRepeat(JsonObject payload)
    {
        if (Text(payload, "repeat") is not { } repeat || !RepeatTokens.Everything.Contains(repeat))
            throw new InvalidOperationException($"The payload of {SetRepeat} names one of these in \"repeat\": {string.Join(", ", RepeatTokens.Everything)}.");
        return new AppleTvRawCommand(true, (session, ct) => session.NowPlaying!.SetRepeatAsync(repeat, ct));
    }

    private static string? Text(JsonObject payload, string name) =>
        payload[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool? Flag(JsonObject payload, string name) =>
        payload[name] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;
}
