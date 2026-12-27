using System.Text.Json.Nodes;

namespace Reeve.Plugins.Reolink.Api;

internal static class ReolinkReader
{
    private static readonly string[] ChannelCommands =
    [
        "GetIsp", "GetIrLights", "GetWhiteLed", "GetPowerLed", "GetZoomFocus", "GetPtzPreset",
        "GetEvents", "GetMdState", "GetAiState",
    ];

    public static async Task<ReolinkHost> DescribeAsync(
        ReolinkApiClient api, string username, CancellationToken cancellationToken)
    {
        var host = await api.SendAsync(
        [
            new ReolinkRequest("GetDevInfo", []),
            new ReolinkRequest("GetChannelstatus", []),
            new ReolinkRequest("GetAbility", new JsonObject { ["User"] = new JsonObject { ["userName"] = username } }),
            new ReolinkRequest("GetNetPort", []),
        ], cancellationToken).ConfigureAwait(false);

        var info = Required(host[0], "DevInfo");
        var status = host[1].Succeeded ? host[1].Value?["status"] as JsonArray : null;
        if (status is null)
        {
            throw new ReolinkApiException("the device does not list its channels (GetChannelstatus); update its firmware");
        }

        var abilities = Required(host[2], "Ability")["abilityChn"] as JsonArray ?? [];
        var ports = Member(host[3], "NetPort");
        var deviceName = ReolinkJson.Text(info["name"]) ?? "Reolink";

        var listed = Listed(status, deviceName);
        var online = listed.Where(c => c.Online).ToList();
        var requests = online.SelectMany(c => ChannelRequests(c.Index)).ToList();
        var replies = requests.Count == 0 ? [] : await api.SendAsync(requests, cancellationToken).ConfigureAwait(false);

        var channels = new List<ReolinkChannel>();
        foreach (var channel in listed)
        {
            var position = online.IndexOf(channel);
            channels.Add(position < 0
                ? channel
                : ReadChannel(
                    channel.Index,
                    channel.Name,
                    abilities.ElementAtOrDefault(channel.Index) as JsonObject ?? [],
                    [.. replies.Skip(position * ChannelCommands.Length).Take(ChannelCommands.Length)]));
        }

        return new ReolinkHost(
            deviceName,
            ReolinkJson.Text(info["model"]) ?? "Reolink",
            ReolinkJson.Number(ports?["rtspPort"]) ?? ReolinkConfig.DefaultRtspPort,
            ReolinkJson.Flag(ports?["rtspEnable"]) ?? true,
            channels);
    }

    private static List<ReolinkChannel> Listed(JsonArray status, string deviceName)
    {
        var listed = new List<ReolinkChannel>();
        foreach (var entry in status.OfType<JsonObject>())
        {
            if (ReolinkJson.Number(entry["channel"]) is not { } index)
            {
                continue;
            }

            var name = ReolinkJson.Text(entry["name"]);
            listed.Add(new ReolinkChannel(
                index,
                string.IsNullOrWhiteSpace(name) ? deviceName : name,
                ReolinkJson.Flag(entry["online"]) ?? false));
        }

        return listed;
    }

    private static IEnumerable<ReolinkRequest> ChannelRequests(int channel) =>
        ChannelCommands.Select(command => new ReolinkRequest(
            command, new JsonObject { ["channel"] = channel }, Convert.ToInt32(command == "GetZoomFocus")));

    public static IReadOnlyList<ReolinkRequest> DetectionRequests(ReolinkChannel channel)
    {
        var param = new JsonObject { ["channel"] = channel.Index };
        return channel.EventSource switch
        {
            ReolinkEventSource.Events => [new ReolinkRequest("GetEvents", param)],
            ReolinkEventSource.MotionAndAi when channel.ReportsAi =>
                [new ReolinkRequest("GetMdState", param), new ReolinkRequest("GetAiState", param.DeepClone().AsObject())],
            ReolinkEventSource.MotionAndAi => [new ReolinkRequest("GetMdState", param)],
            _ => [],
        };
    }

    public static ReolinkDetections ReadDetections(ReolinkChannel channel, IReadOnlyList<ReolinkReply> replies) =>
        channel.EventSource switch
        {
            ReolinkEventSource.Events => FromEvents(replies[0]),
            ReolinkEventSource.MotionAndAi => FromMotionAndAi(replies[0], replies.Count > 1 ? replies[1] : null),
            _ => ReolinkDetections.Nothing,
        };

    private static ReolinkChannel ReadChannel(int index, string name, JsonObject ability, List<ReolinkReply> answers)
    {
        var isp = Member(answers[0], "Isp");
        var infrared = Advertises(ability, "ledControl") ? Member(answers[1], "IrLights") : null;
        var whiteLed = Advertises(ability, "floodLight") ? Member(answers[2], "WhiteLed") : null;
        var powerLed = Advertises(ability, "powerLed") ? Member(answers[3], "PowerLed") : null;
        var statusLed = ReolinkJson.Text(powerLed?["state"]);

        var source = Source(answers);
        var channel = new ReolinkChannel(index, name, Online: true, source, ReportsAi: answers[8].Succeeded);
        return channel with
        {
            HasSiren = Advertises(ability, "supportAudioAlarm") || Advertises(ability, "alarmAudio"),
            HasStatusLed = statusLed is not null,
            DayNight = ReolinkJson.Text(isp?["dayNight"]),
            Isp = isp,
            InfraredLights = ReolinkJson.Text(infrared?["state"]),
            Floodlight = ReolinkJson.Flag(whiteLed?["state"]),
            FloodlightBrightness = ReolinkJson.Number(whiteLed?["bright"]),
            StatusLed = statusLed,
            ZoomRange = ReadZoomRange(answers[4]),
            ZoomPosition = ReolinkJson.Number(answers[4].Value?["ZoomFocus"]?["zoom"]?["pos"]),
            Presets = ReadPresets(answers[5].Succeeded ? answers[5].Value?["PtzPreset"] as JsonArray : null),
            Detections = ReadDetections(channel, source == ReolinkEventSource.Events ? [answers[6]] : [answers[7], answers[8]]),
        };
    }

    private static ReolinkEventSource Source(List<ReolinkReply> answers)
    {
        if (answers[6].Succeeded)
        {
            return ReolinkEventSource.Events;
        }

        return answers[7].Succeeded ? ReolinkEventSource.MotionAndAi : ReolinkEventSource.None;
    }

    private static JsonObject? Member(ReolinkReply reply, string member) =>
        reply.Succeeded ? reply.Value?[member] as JsonObject : null;

    private static bool Advertises(JsonObject ability, string key) =>
        ReolinkJson.Number((ability[key] as JsonObject)?["ver"]) is > 0;

    private static ReolinkZoomRange? ReadZoomRange(ReolinkReply reply)
    {
        if (!reply.Succeeded || reply.Range?["ZoomFocus"]?["zoom"]?["pos"] is not JsonObject range)
        {
            return null;
        }

        return ReolinkJson.Number(range["min"]) is { } min && ReolinkJson.Number(range["max"]) is { } max && max > min
            ? new ReolinkZoomRange(min, max)
            : null;
    }

    private static List<ReolinkPreset>? ReadPresets(JsonArray? listed)
    {
        var presets = new List<ReolinkPreset>();
        foreach (var preset in listed?.OfType<JsonObject>() ?? [])
        {
            if (ReolinkJson.Flag(preset["enable"]) is true
                && ReolinkJson.Number(preset["id"]) is { } id
                && ReolinkJson.Text(preset["name"]) is { Length: > 0 } name
                && presets.TrueForAll(known => known.Name != name))
            {
                presets.Add(new ReolinkPreset(id, name));
            }
        }

        return presets.Count == 0 ? null : presets;
    }

    private static ReolinkDetections FromEvents(ReolinkReply reply)
    {
        if (reply is not { Succeeded: true, Value: { } value })
        {
            return ReolinkDetections.Nothing;
        }

        var (supported, active) = ReadAi(value["ai"] as JsonObject);
        var motion = value["md"] is JsonObject md && ReolinkJson.Flag(md["support"]) is not false
            ? ReolinkJson.Flag(md["alarm_state"])
            : null;
        var visitor = value["visitor"] as JsonObject;
        var doorbell = ReolinkJson.Flag(visitor?["support"]) is true;
        return new ReolinkDetections(motion, supported, active, doorbell, doorbell && ReolinkJson.Flag(visitor?["alarm_state"]) is true);
    }

    private static ReolinkDetections FromMotionAndAi(ReolinkReply motion, ReolinkReply? ai)
    {
        var (supported, active) = ReadAi(ai is { Succeeded: true } ? ai.Value : null);
        return new ReolinkDetections(
            motion.Succeeded ? ReolinkJson.Flag(motion.Value?["state"]) : null, supported, active, Doorbell: false, Visitor: false);
    }

    private static (HashSet<string> Supported, HashSet<string> Active) ReadAi(JsonObject? classes)
    {
        var supported = new HashSet<string>(StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, node) in classes ?? [])
        {
            if (node is not JsonObject state || ReolinkJson.Flag(state["support"]) is not true)
            {
                continue;
            }

            supported.Add(key);
            if (ReolinkJson.Flag(state["alarm_state"]) is true)
            {
                active.Add(key);
            }
        }

        return (supported, active);
    }

    private static JsonObject Required(ReolinkReply reply, string member) =>
        reply is { Succeeded: true, Value: { } value } && value[member] is JsonObject found
            ? found
            : throw new ReolinkApiException(
                $"the device did not answer {reply.Command} (response code {reply.ResponseCode?.ToString() ?? "none"})");
}
