using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.Shared.Mqtt;

namespace Reeve.Plugins.HaMqttDiscovery;

internal sealed class HaCommandPublisher(
    Guid instanceId,
    HaCommandTopicPolicy? commandTopics,
    HaIngestState ingest,
    HaBrokerLink link,
    ILogger logger) : IDisposable
{
    private const int MaxLoggedPayloadLength = 4096;

    private static readonly HashSet<string> JsonLightKeys = new(StringComparer.Ordinal) { "state", "brightness", "color_temp", "color", "effect", "transition", "flash", "white" };

    private readonly SemaphoreSlim _publishLock = new(1, 1);

    public void Dispose() => _publishLock.Dispose();

    public async Task PublishRawAsync(IMqttConnection? candidate, string deviceSourceId, string payloadJson, CancellationToken cancellationToken)
    {
        var payload = ReadRawPayload(deviceSourceId, payloadJson);
        var connection = HaBrokerLink.Connected(candidate);
        if (!ingest.Registry.TryGetCommandRoutes(deviceSourceId, out var routes) || routes is null)
            throw NoCommandRoutes(deviceSourceId);

        var commands = new List<HaMqttCommand>();
        lock (routes)
        {
            if (routes.TryGetValue(HaMqttCommandTranslator.JsonLightCommandKey, out var jsonLightRoute)
                && payload.Keys.Where(JsonLightKeys.Contains).ToArray() is { Length: > 0 } lightKeys)
            {
                var lightCommand = new JsonObject();
                foreach (var key in lightKeys)
                    lightCommand[key] = JsonNode.Parse(payload[key].GetRawText());
                commands.Add(new HaMqttCommand(jsonLightRoute.CommandTopic, lightCommand.ToJsonString()));
                foreach (var key in lightKeys)
                    payload.Remove(key);
            }

            foreach (var (key, value) in payload)
            {
                if (!routes.TryGetValue(key, out var route))
                    throw new NotSupportedException($"HA device '{deviceSourceId}' has no command topic for '{key}', so nothing was published.");
                commands.Add(new HaMqttCommand(route.CommandTopic, route.Render(BuildMqttPayload(value, route))));
            }
        }

        if (commands.Count == 0)
            throw new NotSupportedException($"The command for HA device '{deviceSourceId}' carries no value, so nothing was published.");
        EnsureCommandTopicsAllowed(deviceSourceId, commands.Select(command => command.CommandTopic));

        await PublishAsync(connection, deviceSourceId, commands, raw: true, cancellationToken);
    }

    public static void EnsureRawPayloadReadable(string deviceSourceId, string payloadJson) =>
        _ = ReadRawPayload(deviceSourceId, payloadJson);

    private static Dictionary<string, JsonElement> ReadRawPayload(string deviceSourceId, string payloadJson)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(payloadJson);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException(NotAJsonObject(deviceSourceId, "it is not valid JSON"), nameof(payloadJson), ex);
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new ArgumentException(NotAJsonObject(deviceSourceId, $"it is {Describe(root.ValueKind)}"), nameof(payloadJson));
            if (root.EnumerateObject().GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Skip(1).Any()) is { } repeated)
                throw new ArgumentException(NotAJsonObject(deviceSourceId, $"it names the key '{repeated.Key}' more than once, and keys are matched regardless of case"), nameof(payloadJson));
            return root.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.OrdinalIgnoreCase);
        }
    }

    private static string Describe(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Array => "a JSON array",
        JsonValueKind.String => "a JSON string",
        JsonValueKind.Number => "a JSON number",
        JsonValueKind.True or JsonValueKind.False => "a JSON boolean",
        _ => "JSON null",
    };

    private static string NotAJsonObject(string deviceSourceId, string reason) =>
        $"The command payload for HA device '{deviceSourceId}' must be a JSON object that maps each command key to its value, such as {{\"state\":\"ON\"}}, but {reason}; nothing was published.";

    public async Task PublishTypedAsync(IMqttConnection? candidate, string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        var connection = HaBrokerLink.Connected(candidate);
        if (!ingest.Registry.TryGetDiscoveredDevice(deviceSourceId, out var discovered) || discovered is null
            || !ingest.Registry.TryGetCommandRoutes(deviceSourceId, out var registryRoutes) || registryRoutes is null)
        {
            throw NoCommandRoutes(deviceSourceId);
        }

        Dictionary<string, HaCommandRoute> routes;
        lock (registryRoutes)
        {
            routes = registryRoutes.ToDictionary(
                kvp => kvp.Key,
                kvp => kvp.Value,
                StringComparer.OrdinalIgnoreCase);
        }

        var commands = HaMqttCommandTranslator.Translate(command, discovered, routes);
        EnsureCommandTopicsAllowed(deviceSourceId, commands.Select(c => c.CommandTopic));

        await PublishAsync(connection, deviceSourceId, commands, raw: false, cancellationToken);
    }

    private async Task PublishAsync(
        IMqttConnection connection, string deviceSourceId, IEnumerable<HaMqttCommand> commands, bool raw, CancellationToken cancellationToken)
    {
        await _publishLock.WaitAsync(cancellationToken);
        try
        {
            foreach (var (topic, payload) in commands)
            {
                await link.PublishCommandAsync(connection, topic, payload, cancellationToken);
                LogPublished(deviceSourceId, topic, payload, raw);
            }
        }
        finally
        {
            _publishLock.Release();
        }
    }

    private void LogPublished(string deviceSourceId, string topic, string payload, bool raw)
    {
        if (!logger.IsEnabled(LogLevel.Debug))
            return;
        if (raw)
            logger.LogDebug("[HaDiscovery:{Id}] Published raw command for {DeviceId} to {Topic}: {Payload}.",
                instanceId, HaLogText.Safe(deviceSourceId), HaLogText.Safe(topic), HaLogText.Safe(payload, MaxLoggedPayloadLength));
        else
            logger.LogDebug("[HaDiscovery:{Id}] Published typed command for {DeviceId} to {Topic}: {Payload}.",
                instanceId, HaLogText.Safe(deviceSourceId), HaLogText.Safe(topic), HaLogText.Safe(payload, MaxLoggedPayloadLength));
    }

    private static KeyNotFoundException NoCommandRoutes(string deviceSourceId) =>
        new($"No Home Assistant discovery record with command topics for '{deviceSourceId}'; the command was not published.");

    public void EnsureCommandTopicsAllowed(string deviceSourceId, IEnumerable<string> topics)
    {
        if (commandTopics is null)
            throw new InvalidOperationException("The instance is not configured, so no command is published.");
        foreach (var topic in topics)
        {
            if (commandTopics.IsAllowed(topic, out var reason))
                continue;
            logger.LogWarning("[HaDiscovery:{Id}] Refused a command for {DeviceId} to {Topic}, because {Reason}; nothing was published.",
                instanceId, HaLogText.Safe(deviceSourceId), HaLogText.Safe(topic), reason);
            throw new NotSupportedException(
                $"The command topic {HaLogText.Safe(topic)} of HA device '{HaLogText.Safe(deviceSourceId)}' is not used, because {reason}; nothing was published.");
        }
    }

    private static string BuildMqttPayload(JsonElement value, HaCommandRoute route) =>
        value.ValueKind switch
        {
            JsonValueKind.True => route.PayloadOn ?? "ON",
            JsonValueKind.False => route.PayloadOff ?? "OFF",
            JsonValueKind.String => StringPayload(value.GetString()!, route),
            _ => value.GetRawText(),
        };

    private static string StringPayload(string text, HaCommandRoute route)
    {
        if (route.PayloadOn is { } payloadOn && IsAnyOf(text, "ON", "true", "1"))
            return payloadOn;
        if (route.PayloadOff is { } payloadOff && IsAnyOf(text, "OFF", "false", "0"))
            return payloadOff;
        return text;
    }

    private static bool IsAnyOf(string text, params string[] values) =>
        values.Any(value => string.Equals(text, value, StringComparison.OrdinalIgnoreCase));
}
