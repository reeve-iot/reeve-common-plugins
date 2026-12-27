using System.Globalization;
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
    private const string InfraredCommand = "GetIrLights";
    private const string StatusLedCommand = "GetPowerLed";
    private const string FloodlightCommand = "GetWhiteLed";
    private const string PresetCommand = "GetPtzPreset";

    private const int NotSupported = -9;
    private const int AbilityError = -26;
    private const int Timeout = -8;
    private const int ReadFailed = -12;
    private const int WriteFailed = -13;
    private const int NotReceived = -17;

    private static readonly string[] RestingCommands =
        [IspCommand, InfraredCommand, StatusLedCommand, EventsCommand, MotionCommand, AiCommand];

    private static readonly string[] WakingCommands = [FloodlightCommand, ZoomCommand, PresetCommand];

    public static async Task<ReolinkHost> DescribeAsync(
        ReolinkApiClient api, string username, IReadOnlyDictionary<int, ReolinkChannel> known, CancellationToken cancellationToken)
    {
        var host = await api.SendAsync(
        [
            new ReolinkRequest("GetDevInfo", []),
            new ReolinkRequest("GetChannelstatus", []),
            new ReolinkRequest("GetAbility", new JsonObject { ["User"] = new JsonObject { ["userName"] = username } }),
            new ReolinkRequest("GetNetPort", []),
            new ReolinkRequest("GetLocalLink", []),
        ], cancellationToken).ConfigureAwait(false);
        api.Recheck(host[4]);

        var info = Required(host[0], "DevInfo");
        var status = host[1].Succeeded ? host[1].Value?["status"] as JsonArray : null;
        if (status is null)
        {
            throw new ReolinkDescriptionException(
                $"the device does not list its channels (GetChannelstatus, response code {CodeOf(host[1])}); update its firmware if this lasts");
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
                ? ReadChannel(channel.Index, channel.Name, AbilityOf(abilities, channel.Index),
                    new ChannelAnswers(answers[channel.Index], known.GetValueOrDefault(channel.Index)))
                : channel);
        }

        return new ReolinkHost(
            api.Identity!,
            ReolinkJson.Number(ports?["rtspPort"]),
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

    private static ReolinkChannel ReadChannel(int index, string name, JsonObject ability, ChannelAnswers answers)
    {
        var offers = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            [IspCommand] = !Withholds(ability, "ispDayNight"),
            [InfraredCommand] = Advertises(ability, "ledControl"),
            [FloodlightCommand] = Advertises(ability, "floodLight") || Advertises(ability, "supportFLswitch"),
            [StatusLedCommand] = Advertises(ability, "powerLed") || Advertises(ability, "indicatorLight"),
            [ZoomCommand] = Advertises(ability, "ptzType") || Advertises(ability, "supportDigitalZoom"),
            [PresetCommand] = Advertises(ability, "ptzType"),
        };
        var source = Source(answers);
        var channel = new ReolinkChannel(index, name, Online: true, source, ReportsAi: answers.Has(AiCommand))
        {
            Answered = answers.AnsweredCommands(),
            Kept = answers.KeptCommands(),
            Missing = answers.MissingCommands(command => offers.GetValueOrDefault(command, true)),
            HasSiren = Advertises(ability, "supportAudioAlarm") || Advertises(ability, "alarmAudio"),
        };

        channel = offers[IspCommand] ? answers.Apply(IspCommand, channel, WithIsp, (now, last) => now with { Isp = last.Isp, DayNight = last.DayNight }) : channel;
        channel = offers[InfraredCommand]
            ? answers.Apply(InfraredCommand, channel, WithInfrared, (now, last) => now with { InfraredLights = last.InfraredLights })
            : channel;
        channel = offers[FloodlightCommand]
            ? answers.Apply(FloodlightCommand, channel, WithFloodlight,
                (now, last) => now with { Floodlight = last.Floodlight, FloodlightBrightness = last.FloodlightBrightness })
            : channel;
        channel = offers[StatusLedCommand]
            ? answers.Apply(StatusLedCommand, channel, WithStatusLed,
                (now, last) => now with { StatusLed = last.StatusLed, HasStatusLed = last.HasStatusLed })
            : channel;
        channel = answers.Apply(ZoomCommand, channel, WithZoom,
            (now, last) => now with { ZoomRange = last.ZoomRange, ZoomPosition = last.ZoomPosition });
        channel = answers.Apply(PresetCommand, channel, WithPresets, (now, last) => now with { Presets = last.Presets });
        return channel with
        {
            Detections = ReadDetections(
                channel,
                source == ReolinkEventSource.Events
                    ? [answers[EventsCommand]]
                    : [answers[MotionCommand], answers[AiCommand]]),
        };
    }

    private static ReolinkChannel WithIsp(ReolinkChannel channel, ReolinkReply reply)
    {
        var isp = Member(reply, "Isp");
        return channel with { Isp = isp, DayNight = ReolinkJson.Text(isp?["dayNight"]) };
    }

    private static ReolinkChannel WithInfrared(ReolinkChannel channel, ReolinkReply reply) =>
        channel with { InfraredLights = ReolinkJson.Text(Member(reply, "IrLights")?[StateKey]) };

    private static ReolinkChannel WithFloodlight(ReolinkChannel channel, ReolinkReply reply)
    {
        var led = Member(reply, "WhiteLed");
        return channel with { Floodlight = ReolinkJson.Flag(led?[StateKey]), FloodlightBrightness = ReolinkJson.Number(led?["bright"]) };
    }

    private static ReolinkChannel WithStatusLed(ReolinkChannel channel, ReolinkReply reply)
    {
        var state = ReolinkJson.Text(Member(reply, "PowerLed")?[StateKey]);
        return channel with { StatusLed = state, HasStatusLed = state is not null };
    }

    private static ReolinkChannel WithZoom(ReolinkChannel channel, ReolinkReply reply) => channel with
    {
        ZoomRange = ReadZoomRange(ReolinkJson.Member(reply.Range, "ZoomFocus", "zoom", "pos")),
        ZoomPosition = ReolinkJson.Number(ReolinkJson.Member(reply.Value, "ZoomFocus", "zoom")?["pos"]),
    };

    private static ReolinkChannel WithPresets(ReolinkChannel channel, ReolinkReply reply) =>
        channel with { Presets = ReadPresets(reply.Value?["PtzPreset"] as JsonArray) };

    private static ReolinkEventSource Source(ChannelAnswers answers)
    {
        if (answers.Has(EventsCommand))
        {
            return ReolinkEventSource.Events;
        }

        return answers.Has(MotionCommand) ? ReolinkEventSource.MotionAndAi : ReolinkEventSource.None;
    }

    private sealed class ChannelAnswers(Dictionary<string, ReolinkReply> replies, ReolinkChannel? last)
    {
        public ReolinkReply this[string command] => replies[command];

        public IReadOnlyList<string> KeptCommands() => [.. replies.Keys.Where(IsKept)];

        public HashSet<string> AnsweredCommands() => replies.Keys.Where(Has).ToHashSet(StringComparer.Ordinal);

        public bool Has(string command) =>
            replies.TryGetValue(command, out var reply) && (reply.Succeeded || IsKept(command));

        public IReadOnlyList<string> MissingCommands(Func<string, bool> offered) =>
        [
            .. replies.Where(answer =>
                    answer.Value.ResponseCode is Timeout or ReadFailed or WriteFailed or NotReceived
                    && !IsKept(answer.Key) && offered(answer.Key))
                .Select(answer => answer.Key),
        ];

        public ReolinkChannel Apply(
            string command, ReolinkChannel channel,
            Func<ReolinkChannel, ReolinkReply, ReolinkChannel> read, Func<ReolinkChannel, ReolinkChannel, ReolinkChannel> keep)
        {
            if (IsKept(command))
            {
                return keep(channel, last!);
            }

            return replies.TryGetValue(command, out var reply) && reply.Succeeded ? read(channel, reply) : channel;
        }

        private bool IsKept(string command) =>
            last?.Answered.Contains(command) is true
            && replies.TryGetValue(command, out var reply)
            && reply is { Succeeded: false, ResponseCode: not (NotSupported or AbilityError) };
    }

    private static JsonObject? Member(ReolinkReply reply, string member) =>
        reply.Succeeded ? ReolinkJson.Member(reply.Value, member) : null;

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
        var active = ReadAi(classes);
        var visitor = value["visitor"] as JsonObject;
        return new ReolinkDetections(
            Motion(value["md"] as JsonObject, classes?["other"] as JsonObject),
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

        var active = ReadAi(ai?.Value);
        return new ReolinkDetections(ReolinkJson.Flag(motion.Value?[StateKey]), active, Visitor: false);
    }

    private static HashSet<string> ReadAi(JsonObject? classes) =>
        (classes ?? []).Where(entry => entry.Key != ChannelKey && IsActive(entry.Value))
        .Select(entry => entry.Key)
        .ToHashSet(StringComparer.Ordinal);

    private static bool IsActive(JsonNode? node) =>
        node is JsonObject state
            ? ReolinkJson.Flag(state[SupportKey]) is true && ReolinkJson.Flag(state[AlarmStateKey]) is true
            : ReolinkJson.Flag(node) is true;

    private static JsonObject Required(ReolinkReply reply, string member) =>
        reply is { Succeeded: true, Value: { } value } && value[member] is JsonObject found
            ? found
            : throw new ReolinkDescriptionException(
                $"the device did not answer {reply.Command} (response code {CodeOf(reply)})");

    private static string CodeOf(ReolinkReply reply) =>
        reply.ResponseCode?.ToString(CultureInfo.InvariantCulture) ?? "none";
}
