using System.Globalization;
using System.Text.Json;
using static Reeve.Plugins.Zigbee2Mqtt.Zigbee2MqttKeys;

namespace Reeve.Plugins.Zigbee2Mqtt;

internal static class Zigbee2MqttPayloads
{
    internal static (string EventType, Reeve.Contracts.DeviceEventPayload Payload) MapZ2MActionToEvent(string action)
    {
        var a = action.Trim();

        if (a.StartsWith("scene_", StringComparison.OrdinalIgnoreCase))
        {
            var sceneId = a["scene_".Length..];
            return (Reeve.Contracts.DeviceEventTypeTokens.SceneControllerScene,
                new Reeve.Contracts.DeviceEventPayload(SceneId: sceneId));
        }

        var parts = a.Split('_');
        if (parts.Length == 2 && int.TryParse(parts[0], out var buttonNum1Based))
        {
            var gesture = parts[1].ToLowerInvariant();
            var buttonIndex0Based = buttonNum1Based - 1;
            return gesture switch
            {
                "single" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonSingleClick,
                    new Reeve.Contracts.DeviceEventPayload(ButtonIndex: buttonIndex0Based)),
                "double" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonDoubleClick,
                    new Reeve.Contracts.DeviceEventPayload(ButtonIndex: buttonIndex0Based)),
                "triple" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonTripleClick,
                    new Reeve.Contracts.DeviceEventPayload(ButtonIndex: buttonIndex0Based)),
                "hold" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonHold,
                    new Reeve.Contracts.DeviceEventPayload(ButtonIndex: buttonIndex0Based)),
                "release" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonRelease,
                    new Reeve.Contracts.DeviceEventPayload(ButtonIndex: buttonIndex0Based)),
                _ => (Reeve.Contracts.DeviceEventTypeTokens.Raw,
                    new Reeve.Contracts.DeviceEventPayload(Raw: action))
            };
        }

        return a.ToLowerInvariant() switch
        {
            "single" or "on" or "1" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonSingleClick,
                new Reeve.Contracts.DeviceEventPayload(ButtonIndex: 0)),
            "double" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonDoubleClick,
                new Reeve.Contracts.DeviceEventPayload(ButtonIndex: 0)),
            "triple" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonTripleClick,
                new Reeve.Contracts.DeviceEventPayload(ButtonIndex: 0)),
            "hold" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonHold,
                new Reeve.Contracts.DeviceEventPayload(ButtonIndex: 0)),
            "release" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonRelease,
                new Reeve.Contracts.DeviceEventPayload(ButtonIndex: 0)),
            _ => (Reeve.Contracts.DeviceEventTypeTokens.Raw,
                new Reeve.Contracts.DeviceEventPayload(Raw: action))
        };
    }

    internal static (bool IsOnline, string State) ParseBridgeState(string payload)
    {
        var raw = (payload ?? string.Empty).Trim();

        string state;
        try
        {
            using var document = JsonDocument.Parse(raw);
            state = document.RootElement.ValueKind switch
            {
                JsonValueKind.Object when document.RootElement.TryGetProperty(StateKey, out var stateEl)
                    && stateEl.ValueKind == JsonValueKind.String => stateEl.GetString() ?? raw,
                JsonValueKind.String => document.RootElement.GetString() ?? raw,
                _ => raw,
            };
        }
        catch (JsonException)
        {
            state = raw.Trim('"');
        }

        state = state.Trim();
        var isOnline = string.Equals(state, OnlineState, StringComparison.OrdinalIgnoreCase);
        return (isOnline, state);
    }

    internal static bool ParseOnline(string payload)
    {
        var value = payload.Trim();

        if (value.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(value);
                if (doc.RootElement.TryGetProperty(StateKey, out var stateProp))
                {
                    var stateStr = stateProp.ValueKind == JsonValueKind.String ? stateProp.GetString() : stateProp.ToString();
                    return string.Equals(stateStr, OnlineState, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (JsonException) { }
            return false;
        }

        return string.Equals(value.Trim('"'), OnlineState, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly long MaxEpochMilliseconds = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    internal static DateTimeOffset? TryParseLastSeen(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("last_seen", out var lastSeen))
            {
                return null;
            }

            if (lastSeen.ValueKind == JsonValueKind.Number)
            {
                return lastSeen.TryGetInt64(out var epochMs) && epochMs >= 0 && epochMs <= MaxEpochMilliseconds
                    ? DateTimeOffset.FromUnixTimeMilliseconds(epochMs)
                    : null;
            }

            if (lastSeen.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var raw = lastSeen.GetString();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto) ||
                DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dto))
            {
                return dto;
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }
}
