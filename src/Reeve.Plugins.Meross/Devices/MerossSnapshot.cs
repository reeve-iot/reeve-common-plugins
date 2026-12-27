using System.Text.Json.Nodes;
using Reeve.Plugins.Meross.Protocol;

namespace Reeve.Plugins.Meross.Devices;

internal sealed record MerossPoll(string Id, string Namespace, JsonObject Payload, bool Slow = false);

internal sealed class MerossSnapshot(JsonObject allPayload, IReadOnlyDictionary<string, IReadOnlyList<JsonObject>> replies)
{
    private static readonly JsonObject Empty = [];

    public JsonObject Digest { get; } = allPayload.Child(MerossKeys.All).Child("digest") ?? allPayload.Child(MerossKeys.All).Child("control") ?? Empty;

    public DateOnly? DeviceDate { get; } = ReadDeviceDate(allPayload.Child(MerossKeys.All).Child("system").Child("time"));

    public MerossSnapshot With(JsonObject newAllPayload) => new(newAllPayload, replies);

    public JsonObject? Reply(string @namespace) =>
        replies.TryGetValue(@namespace, out var payloads) && payloads.Count > 0 ? payloads[0] : null;

    public IEnumerable<JsonObject> Entries(string @namespace, string key) =>
        replies.TryGetValue(@namespace, out var payloads)
            ? payloads.SelectMany(payload => MerossJson.Items(payload[key]))
            : [];

    private static DateOnly? ReadDeviceDate(JsonObject? time)
    {
        if (time.Integer("timestamp") is not (> 0 and var timestamp))
        {
            return null;
        }

        var offset = (time?["timeRule"] as JsonArray)?.OfType<JsonArray>()
            .Where(rule => rule.Count > 1 && MerossJson.Number(rule[0]) <= timestamp)
            .MaxBy(rule => MerossJson.Number(rule[0])) is { } current
                ? MerossJson.Number(current[1]) ?? 0
                : 0;

        return DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(timestamp + (long)offset).UtcDateTime);
    }
}
