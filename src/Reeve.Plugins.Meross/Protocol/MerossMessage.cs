using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.Meross.Protocol;

internal static class MerossMessage
{
    public const int InvalidKeyErrorCode = 5001;
    private const string Sender = "reeve";

    public static string NewMessageId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public static string Sign(string messageId, string key, long timestamp) =>
        Convert.ToHexStringLower(MD5.HashData(
            Encoding.UTF8.GetBytes(messageId + key + timestamp.ToString(CultureInfo.InvariantCulture))));

    public static JsonObject Build(
        string @namespace, string method, JsonObject payload, string key, string messageId, long timestamp) =>
        new()
        {
            ["header"] = new JsonObject
            {
                ["messageId"] = messageId,
                ["namespace"] = @namespace,
                ["method"] = method,
                ["payloadVersion"] = 1,
                ["triggerSrc"] = Sender,
                ["from"] = Sender,
                ["timestamp"] = timestamp,
                ["timestampMs"] = 0,
                ["sign"] = Sign(messageId, key, timestamp),
            },
            ["payload"] = payload.DeepClone(),
        };

    public static JsonObject ReadReply(string text, string @namespace, string requestMethod, string? expectedUuid = null)
    {
        JsonObject? reply;
        try
        {
            reply = JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException ex)
        {
            throw new MerossProtocolException(
                $"The device answered {@namespace} with text that is not complete JSON; a reply that exceeds the device's buffer is cut off.", ex);
        }

        var header = reply.Child("header")
            ?? throw new MerossProtocolException($"The device answered {@namespace} without a message header.");
        if (expectedUuid is not null && SenderUuid(header) is { } sender
            && !string.Equals(sender, expectedUuid, StringComparison.OrdinalIgnoreCase))
        {
            throw new MerossOtherDeviceException();
        }

        var payload = reply.Child("payload") ?? [];
        var method = header.Text("method");

        if (method == MerossMethods.Error)
        {
            var code = payload.Child("error").Integer("code");
            throw code == InvalidKeyErrorCode ? new MerossKeyException() : new MerossDeviceErrorException(@namespace, code);
        }

        var expected = requestMethod == MerossMethods.Set ? MerossMethods.SetAck : MerossMethods.GetAck;
        if (method != expected || header.Text("namespace") != @namespace)
        {
            throw new MerossProtocolException(
                $"The device answered {requestMethod} {@namespace} with {method ?? "no method"} {header.Text("namespace") ?? "and no namespace"}.");
        }

        return payload;
    }

    private static string? SenderUuid(JsonObject header) =>
        header.Text("uuid")
        ?? (header.Text("from")?.Split('/') is ["", "appliance", { Length: > 0 } uuid, ..] ? uuid : null);
}
