using System.Text.Json.Nodes;

namespace Reeve.Plugins.Reolink.Api;

internal static class ReolinkReader
{
    private const string ChannelKey = "channel";
    private const string StateKey = "state";
    private const string AlarmStateKey = "alarm_state";
    private const string EventsCommand = "GetEvents";
    private const string MotionCommand = "GetMdState";
    private const string AiCommand = "GetAiState";
    private const string SupportKey = "support";
    private const string IspCommand = "GetIsp";
    private const string ZoomCommand = "GetZoomFocus";

    private static readonly string[] RestingCommands =
        [IspCommand, "GetIrLights", "GetPowerLed", EventsCommand, MotionCommand, AiCommand];

    private static readonly string[] WakingCommands = ["GetWhiteLed", ZoomCommand, "GetPtzPreset"];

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
        var requests = online.SelectMany(c => ChannelRequests(c.Index, AbilityOf(abilities, c.Index))).ToList();
        var replies = requests.Count == 0 ? [] : await api.SendAsync([.. requests.Select(r => r.Request)], cancellationToken).ConfigureAwait(false);
        var answers = online.ToDictionary(c => c.Index, _ => new Dictionary<string, ReolinkReply>(StringComparer.Ordinal));
        for (var i = 0; i < requests.Count; i++)
        {
            answers[requests[i].Channel][requests[i].Request.Command] = replies[i];
        }

        var channels = new List<ReolinkChannel>();
        foreach (var channel in listed)
        {
            channels.Add(channel.Online
                ? ReadChannel(channel.Index, channel.Name, AbilityOf(abilities, channel.Index), answers[channel.Index])
                : channel);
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
            if (ReolinkJson.Number(entry[ChannelKey]) is not { } index)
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

    private static JsonObject AbilityOf(JsonArray abilities, int channel) =>
        abilities.ElementAtOrDefault(channel) as JsonObject ?? [];

    private static IEnumerable<(int Channel, ReolinkRequest Request)> ChannelRequests(int channel, JsonObject ability) =>
        (Advertises(ability, "battery") ? RestingCommands : [.. RestingCommands, .. WakingCommands])
        .Select(command => (channel, new ReolinkRequest(
            command, new JsonObject { [ChannelKey] = channel }, Convert.ToInt32(command == ZoomCommand))));

    public static async Task<ReolinkChannel> WithCurrentIspAsync(
        ReolinkApiClient api, ReolinkChannel channel, CancellationToken cancellationToken)
    {
        var replies = await api.SendAsync(
            [new ReolinkRequest(IspCommand, new JsonObject { [ChannelKey] = channel.Index })], cancellationToken).ConfigureAwait(false);
        return channel with { Isp = Required(replies[0], "Isp") };
    }

    public static IReadOnlyList<ReolinkRequest> DetectionRequests(ReolinkChannel channel)
    {
        var param = new JsonObject { [ChannelKey] = channel.Index };
        return channel.EventSource switch
        {
            ReolinkEventSource.Events => [new ReolinkRequest(EventsCommand, param)],
            ReolinkEventSource.MotionAndAi when channel.ReportsAi =>
                [new ReolinkRequest(MotionCommand, param), new ReolinkRequest(AiCommand, param.DeepClone().AsObject())],
            ReolinkEventSource.MotionAndAi => [new ReolinkRequest(MotionCommand, param)],
            _ => [],
        };
    }

    public static ReolinkDetections? ReadDetections(ReolinkChannel channel, IReadOnlyList<ReolinkReply> replies) =>
        channel.EventSource switch
        {
            ReolinkEventSource.Events => FromEvents(replies[0]),
            ReolinkEventSource.MotionAndAi => FromMotionAndAi(replies[0], channel.ReportsAi ? replies[1] : null),
            _ => ReolinkDetections.Nothing,
        };

    private static ReolinkChannel ReadChannel(
        int index, string name, JsonObject ability, Dictionary<string, ReolinkReply> answers)
    {
        var isp = Member(answers[IspCommand], "Isp");
        var infrared = Advertises(ability, "ledControl") ? Member(answers["GetIrLights"], "IrLights") : null;
        var whiteLed = Advertises(ability, "floodLight") || Advertises(ability, "supportFLswitch")
            ? Member(answers.GetValueOrDefault("GetWhiteLed"), "WhiteLed")
            : null;
        var powerLed = Advertises(ability, "powerLed") || Advertises(ability, "indicatorLight")
            ? Member(answers["GetPowerLed"], "PowerLed")
            : null;
        var statusLed = ReolinkJson.Text(powerLed?[StateKey]);
        var zoomFocus = answers.GetValueOrDefault(ZoomCommand) is { Succeeded: true } zoom ? zoom : null;
        var presets = answers.GetValueOrDefault("GetPtzPreset") is { Succeeded: true } ptz ? ptz : null;

        var source = Source(answers);
        var channel = new ReolinkChannel(index, name, Online: true, source, ReportsAi: answers[AiCommand].Succeeded);
        return channel with
        {
            HasSiren = Advertises(ability, "supportAudioAlarm") || Advertises(ability, "alarmAudio"),
            HasStatusLed = statusLed is not null,
            DayNight = Withholds(ability, "ispDayNight") ? null : ReolinkJson.Text(isp?["dayNight"]),
            Isp = isp,
            InfraredLights = ReolinkJson.Text(infrared?[StateKey]),
            Floodlight = ReolinkJson.Flag(whiteLed?[StateKey]),
            FloodlightBrightness = ReolinkJson.Number(whiteLed?["bright"]),
            StatusLed = statusLed,
            ZoomRange = ReadZoomRange(ReolinkJson.Member(zoomFocus?.Range, "ZoomFocus", "zoom", "pos")),
            ZoomPosition = ReolinkJson.Number(ReolinkJson.Member(zoomFocus?.Value, "ZoomFocus", "zoom")?["pos"]),
            Presets = ReadPresets(presets?.Value?["PtzPreset"] as JsonArray),
            Detections = ReadDetections(
                channel, source == ReolinkEventSource.Events ? [answers[EventsCommand]] : [answers[MotionCommand], answers[AiCommand]]),
        };
    }

    private static ReolinkEventSource Source(Dictionary<string, ReolinkReply> answers)
    {
        if (answers[EventsCommand].Succeeded)
        {
            return ReolinkEventSource.Events;
        }

        return answers[MotionCommand].Succeeded ? ReolinkEventSource.MotionAndAi : ReolinkEventSource.None;
    }

    private static JsonObject? Member(ReolinkReply? reply, string member) =>
        reply is { Succeeded: true } ? ReolinkJson.Member(reply.Value, member) : null;

    private static bool Advertises(JsonObject ability, string key) =>
        ReolinkJson.Number(ReolinkJson.Member(ability, key)?["ver"]) is > 0;

    private static bool Withholds(JsonObject ability, string key) =>
        ReolinkJson.Number(ReolinkJson.Member(ability, key)?["ver"]) is 0;

    private static ReolinkZoomRange? ReadZoomRange(JsonObject? range) =>
        ReolinkJson.Number(range?["min"]) is { } min && ReolinkJson.Number(range?["max"]) is { } max && max > min
            ? new ReolinkZoomRange(min, max)
            : null;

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

    private static ReolinkDetections? FromEvents(ReolinkReply reply)
    {
        if (reply is not { Succeeded: true, Value: { } value })
        {
            return null;
        }

        var classes = value["ai"] as JsonObject;
        var (supported, active) = ReadAi(classes);
        var visitor = value["visitor"] as JsonObject;
        return new ReolinkDetections(
            Motion(value["md"] as JsonObject, classes?["other"] as JsonObject),
            supported,
            active,
            ReolinkJson.Flag(visitor?[SupportKey]) is true && ReolinkJson.Flag(visitor?[AlarmStateKey]) is true);
    }

    private static bool? Motion(JsonObject? picture, JsonObject? infraredSensor)
    {
        if (picture is not null && ReolinkJson.Flag(picture[SupportKey]) is not false)
        {
            return ReolinkJson.Flag(picture[AlarmStateKey]);
        }

        return ReolinkJson.Flag(infraredSensor?[SupportKey]) is true ? ReolinkJson.Flag(infraredSensor?[AlarmStateKey]) : null;
    }

    private static ReolinkDetections? FromMotionAndAi(ReolinkReply motion, ReolinkReply? ai)
    {
        if (!motion.Succeeded || ai is { Succeeded: false })
        {
            return null;
        }

        var (supported, active) = ReadAi(ai?.Value);
        return new ReolinkDetections(ReolinkJson.Flag(motion.Value?[StateKey]), supported, active, Visitor: false);
    }

    private static (HashSet<string> Supported, HashSet<string> Active) ReadAi(JsonObject? classes)
    {
        var supported = new HashSet<string>(StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, node) in classes ?? [])
        {
            if (key == ChannelKey || Alarm(node) is not { } alarm)
            {
                continue;
            }

            supported.Add(key);
            if (alarm)
            {
                active.Add(key);
            }
        }

        return (supported, active);
    }

    private static bool? Alarm(JsonNode? node)
    {
        if (node is not JsonObject state)
        {
            return ReolinkJson.Flag(node);
        }

        return ReolinkJson.Flag(state[SupportKey]) is true ? ReolinkJson.Flag(state[AlarmStateKey]) is true : null;
    }

    private static JsonObject Required(ReolinkReply reply, string member) =>
        reply is { Succeeded: true, Value: { } value } && value[member] is JsonObject found
            ? found
            : throw new ReolinkApiException(
                $"the device did not answer {reply.Command} (response code {reply.ResponseCode?.ToString() ?? "none"})");
}
