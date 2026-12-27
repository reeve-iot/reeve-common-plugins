using System.Text.Json.Nodes;
using Reeve.Plugins.Meross.Protocol;

namespace Reeve.Plugins.Meross.Devices;

internal sealed record MerossPoll(string Id, string Namespace, JsonObject Payload, bool Slow = false);

internal sealed class MerossSnapshot(JsonObject allPayload, IReadOnlyDictionary<string, IReadOnlyList<JsonObject>> replies)
{
    private static readonly JsonObject Empty = [];

    public JsonObject Digest { get; } = allPayload.Child("all").Child("digest") ?? allPayload.Child("all").Child("control") ?? Empty;

    public JsonObject? Reply(string @namespace) =>
        replies.TryGetValue(@namespace, out var payloads) && payloads.Count > 0 ? payloads[0] : null;

    public IEnumerable<JsonObject> Entries(string @namespace, string key) =>
        replies.TryGetValue(@namespace, out var payloads)
            ? payloads.SelectMany(payload => MerossJson.Items(payload[key]))
            : [];
}
