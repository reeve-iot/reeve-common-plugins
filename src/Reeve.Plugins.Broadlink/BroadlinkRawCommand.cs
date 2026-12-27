using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.Plugins.Broadlink.Canonical;
using Reeve.Plugins.Broadlink.Codes;

namespace Reeve.Plugins.Broadlink;

internal enum BroadlinkRawOperation
{
    Send,
    LearnStart,
    LearnSweepCheck,
    LearnCapture,
    LearnCancel,
    DeleteCode,
}

internal sealed record BroadlinkSend(string? Name, byte[]? Packet);

internal sealed record BroadlinkRawCommand(BroadlinkRawOperation Operation, string CommandName, string PayloadJson)
{
    private const string InternalPrefix = "broadlink.internal.";
    private const string Base64Prefix = "b64:";

    public IReadOnlyList<BroadlinkSend> Sends { get; init; } = [];

    public string? Name { get; init; }

    public bool Radio { get; init; }

    public double? Megahertz { get; init; }

    public Guid? ActorUserId { get; init; }

    public static BroadlinkRawCommand LearnStart(string name, bool radio, double? megahertz) =>
        Internal(BroadlinkRawOperation.LearnStart, name, radio, megahertz);

    public static BroadlinkRawCommand LearnSweepCheck() => Internal(BroadlinkRawOperation.LearnSweepCheck, null, true, null);

    public static BroadlinkRawCommand LearnCapture(string name, bool radio, Guid? actorUserId) =>
        Internal(BroadlinkRawOperation.LearnCapture, name, radio, null, actorUserId);

    public static BroadlinkRawCommand LearnCancel() => Internal(BroadlinkRawOperation.LearnCancel, null, false, null);

    public static BroadlinkRawCommand DeleteCode(string name, Guid? actorUserId) =>
        Internal(BroadlinkRawOperation.DeleteCode, name, false, null, actorUserId);

    public static BroadlinkRawCommand Parse(string commandName, string payloadJson)
    {
        JsonObject payload;
        try
        {
            payload = JsonNode.Parse(payloadJson) as JsonObject ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new ArgumentException("A Broadlink command needs a JSON object as its payload.");
        }

        if (commandName.StartsWith(InternalPrefix, StringComparison.Ordinal))
        {
            return ParseInternal(commandName, payloadJson, payload);
        }

        var sends = new List<BroadlinkSend>();
        foreach (var (key, node) in payload)
        {
            var text = node is JsonValue value && value.TryGetValue<string>(out var parsed) ? parsed : null;
            sends.Add(key switch
            {
                BroadlinkKeys.SendCommand when BroadlinkCodeStore.IsValidName(text) => new BroadlinkSend(text, null),
                BroadlinkKeys.SendCommand => throw new ArgumentException(
                    $"'{BroadlinkKeys.SendCommand}' takes the name of a learned code."),
                BroadlinkKeys.SendCode => new BroadlinkSend(null, DecodePacket(text)),
                _ => throw new NotSupportedException($"A Broadlink device has no writable property '{key}'."),
            });
        }

        if (sends.Count == 0)
        {
            throw new ArgumentException("The command names no code to send.");
        }

        return new BroadlinkRawCommand(BroadlinkRawOperation.Send, commandName, payloadJson) { Sends = sends };
    }

    private static byte[] DecodePacket(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException($"'{BroadlinkKeys.SendCode}' takes a Broadlink code in base64.");
        }

        var encoded = text.StartsWith(Base64Prefix, StringComparison.Ordinal) ? text[Base64Prefix.Length..] : text;
        try
        {
            var packet = Convert.FromBase64String(encoded.Trim());
            return packet.Length >= 4
                ? packet
                : throw new ArgumentException($"'{BroadlinkKeys.SendCode}' holds a code that is too short to be a Broadlink code.");
        }
        catch (FormatException)
        {
            throw new ArgumentException($"'{BroadlinkKeys.SendCode}' is not valid base64.");
        }
    }

    private static BroadlinkRawCommand ParseInternal(string commandName, string payloadJson, JsonObject payload)
    {
        if (!Enum.TryParse<BroadlinkRawOperation>(commandName[InternalPrefix.Length..], out var operation)
            || operation == BroadlinkRawOperation.Send)
        {
            throw new NotSupportedException($"Unknown Broadlink command '{commandName}'.");
        }

        var name = payload["name"]?.GetValue<string>();
        if (name is not null && !BroadlinkCodeStore.IsValidName(name))
        {
            throw new ArgumentException("The code name is not valid.");
        }

        if (name is null && operation is BroadlinkRawOperation.LearnStart or BroadlinkRawOperation.LearnCapture
                or BroadlinkRawOperation.DeleteCode)
        {
            throw new ArgumentException("The command needs a code name.");
        }

        return new BroadlinkRawCommand(operation, commandName, payloadJson)
        {
            Name = name,
            Radio = payload["radio"]?.GetValue<bool>() ?? false,
            Megahertz = payload["megahertz"]?.GetValue<double>(),
            ActorUserId = payload["user"]?.GetValue<Guid>(),
        };
    }

    private static BroadlinkRawCommand Internal(BroadlinkRawOperation operation, string? name, bool radio, double? megahertz, Guid? actorUserId = null)
    {
        var payload = new JsonObject { ["radio"] = radio };
        if (name is not null)
        {
            payload["name"] = name;
        }

        if (megahertz is { } value)
        {
            payload["megahertz"] = value;
        }

        if (actorUserId is { } user)
        {
            payload["user"] = user;
        }

        return new BroadlinkRawCommand(operation, InternalPrefix + operation, payload.ToJsonString())
        {
            Name = name,
            Radio = radio,
            Megahertz = megahertz,
            ActorUserId = actorUserId,
        };
    }
}
