using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Meross.Tests;

internal sealed record SimulatedRequest(string Namespace, string Method, JsonNode Payload);

internal sealed class MerossSimulator : HttpMessageHandler, IHttpEgress
{
    public const string Key = "simulator-key";
    public const string Uuid = "21010000000000000000aabbccddeeff";

    private const int InvalidKey = 5001;
    private const int Refused = 5000;

    private readonly Lock gate = new();
    private readonly JsonObject all;
    private readonly JsonObject ability;
    private readonly Dictionary<string, JsonObject> replies = [];
    private readonly List<SimulatedRequest> requests = [];
    private readonly List<Uri> addresses = [];

    public MerossSimulator(string fixture)
    {
        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture + ".json")))!.AsObject();
        all = root["all"]!.DeepClone().AsObject();
        ability = root["ability"]!.DeepClone().AsObject();
        all["system"]!["hardware"]!["uuid"] = Uuid;
        foreach (var (name, reply) in root["replies"]!.AsObject())
        {
            replies[name] = reply!.DeepClone().AsObject();
        }

        RecordedGets = root["recordedGets"]!.AsObject()
            .SelectMany(entry => entry.Value!.AsArray().Select(payload => new SimulatedRequest(entry.Key, "GET", payload!.DeepClone())))
            .ToList();

        RecordedSets = root["recordedSets"]!.AsArray()
            .Select(set => new SimulatedRequest(set!["namespace"]!.GetValue<string>(), "SET", set["payload"]!.DeepClone()))
            .ToList();
    }

    public IReadOnlyList<SimulatedRequest> RecordedGets { get; }

    public IReadOnlyList<SimulatedRequest> RecordedSets { get; }

    public bool Unreachable { get; set; }

    public int? CutRepliesAt { get; set; }

    public IReadOnlyList<SimulatedRequest> Requests
    {
        get
        {
            lock (gate)
            {
                return requests.ToArray();
            }
        }
    }

    public IReadOnlyList<Uri> Addresses
    {
        get
        {
            lock (gate)
            {
                return addresses.ToArray();
            }
        }
    }

    public IEnumerable<SimulatedRequest> Sets => Requests.Where(request => request.Method == "SET");

    public void Change(Action<JsonObject, Dictionary<string, JsonObject>> change)
    {
        lock (gate)
        {
            change(State, replies);
        }
    }

    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) =>
        new(this, disposeHandler: false) { Timeout = options?.Timeout ?? TimeSpan.FromSeconds(30) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Unreachable)
        {
            throw new HttpRequestException("No route to host");
        }

        var body = await request.Content!.ReadAsStringAsync(cancellationToken);
        var message = JsonNode.Parse(body)!.AsObject();
        string answer;

        lock (gate)
        {
            addresses.Add(request.RequestUri!);
            answer = Answer(message["header"]!.AsObject(), message["payload"]!);
        }

        if (CutRepliesAt is { } limit && answer.Length > limit)
        {
            answer = answer[..limit];
        }

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
    }

    private JsonObject State => (all["digest"] ?? all["control"])!.AsObject();

    private string Answer(JsonObject header, JsonNode payload)
    {
        var name = header["namespace"]!.GetValue<string>();
        var method = header["method"]!.GetValue<string>();
        var messageId = header["messageId"]!.GetValue<string>();
        var timestamp = header["timestamp"]!.GetValue<long>();

        if (ability.ContainsKey("Appliance.Encrypt.ECDHE") && name != "Appliance.System.Ability")
        {
            throw new HttpRequestException("Connection reset by peer");
        }

        if (header["sign"]!.GetValue<string>() != Digest(messageId, timestamp))
        {
            return Envelope(name, "ERROR", messageId, Error(InvalidKey));
        }

        requests.Add(new SimulatedRequest(name, method, payload.DeepClone()));

        var reply = method == "SET" ? Set(name, payload.AsObject()) : Get(name, payload.AsObject());
        return reply is null
            ? Envelope(name, "ERROR", messageId, Error(Refused))
            : Envelope(name, method + "ACK", messageId, reply);
    }

    private static JsonObject Error(int code) => new() { ["error"] = new JsonObject { ["code"] = code } };

    private static string Digest(string messageId, long timestamp) =>
        Convert.ToHexString(MD5.HashData(Encoding.ASCII.GetBytes(
            string.Concat(messageId, Key, timestamp.ToString(CultureInfo.InvariantCulture))))).ToLowerInvariant();

    private static string Envelope(string name, string method, string messageId, JsonObject payload)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["messageId"] = messageId,
                ["namespace"] = name,
                ["method"] = method,
                ["payloadVersion"] = 1,
                ["from"] = $"/appliance/{Uuid}/publish",
                ["timestamp"] = timestamp,
                ["timestampMs"] = 0,
                ["sign"] = Digest(messageId, timestamp),
            },
            ["payload"] = payload,
        }.ToJsonString();
    }

    private JsonObject? Get(string name, JsonObject payload)
    {
        switch (name)
        {
            case "Appliance.System.All":
                return new JsonObject { ["all"] = all.DeepClone() };
            case "Appliance.System.Ability":
                return new JsonObject { ["ability"] = ability.DeepClone() };
        }

        if (!ability.ContainsKey(name) || !replies.TryGetValue(name, out var recorded))
        {
            return null;
        }

        if (name is "Appliance.Hub.Mts100.All" or "Appliance.Hub.Sensor.All" && payload["all"] is JsonArray { Count: > 0 } asked)
        {
            var wanted = asked.Select(entry => entry!["id"]!.GetValue<string>()).ToHashSet();
            var chosen = new JsonArray();
            foreach (var entry in recorded["all"]!.AsArray().Where(entry => wanted.Contains(entry!["id"]!.GetValue<string>())))
            {
                chosen.Add(entry!.DeepClone());
            }

            return new JsonObject { ["all"] = chosen };
        }

        return recorded.DeepClone().AsObject();
    }

    private JsonObject? Set(string name, JsonObject payload)
    {
        if (!ability.ContainsKey(name))
        {
            return null;
        }

        return name switch
        {
            "Appliance.Control.ToggleX" => SetToggleX(payload["togglex"]!),
            "Appliance.Control.Toggle" => Merge(State["toggle"]!.AsObject(), payload["toggle"]!.AsObject()),
            "Appliance.Control.Light" => Merge(State["light"]!.AsObject(), payload["light"]!.AsObject()),
            "Appliance.GarageDoor.State" => SetGarageDoor(payload["state"]!.AsObject()),
            "Appliance.RollerShutter.Position" => SetShutter(payload["position"]!.AsObject()),
            "Appliance.Control.Thermostat.Mode" => SetThermostat(payload["mode"]!.AsArray()),
            "Appliance.Hub.ToggleX" => SetValves(payload["togglex"]!.AsArray(), (valve, change) => valve["togglex"]!["onoff"] = change["onoff"]!.DeepClone()),
            "Appliance.Hub.Mts100.Mode" => SetValves(payload["mode"]!.AsArray(), (valve, change) => valve["mode"]!["state"] = change["state"]!.DeepClone()),
            "Appliance.Hub.Mts100.Temperature" => SetValves(payload["temperature"]!.AsArray(), (valve, change) => Merge(valve["temperature"]!.AsObject(), change, "id")),
            _ => null,
        };
    }

    private static JsonObject Merge(JsonObject target, JsonObject change, string? skip = null)
    {
        foreach (var (member, value) in change)
        {
            if (member != skip)
            {
                target[member] = value!.DeepClone();
            }
        }

        return [];
    }

    private static JsonObject Entry(JsonNode list, string member, JsonNode wanted) =>
        list.AsArray().Select(entry => entry!.AsObject()).First(entry => entry[member]!.ToJsonString() == wanted.ToJsonString());

    private JsonObject SetToggleX(JsonNode change)
    {
        foreach (var one in change is JsonArray many ? many.Select(item => item!.AsObject()) : [change.AsObject()])
        {
            Entry(State["togglex"]!, "channel", one["channel"]!)["onoff"] = one["onoff"]!.DeepClone();
        }

        return [];
    }

    private JsonObject SetGarageDoor(JsonObject change)
    {
        var door = Entry(State["garageDoor"]!, "channel", change["channel"]!);
        var moved = door["open"]!.GetValue<int>() != change["open"]!.GetValue<int>();
        door["open"] = change["open"]!.DeepClone();
        var reported = door.DeepClone().AsObject();
        reported["execute"] = moved ? 1 : 0;
        return new JsonObject { ["state"] = reported };
    }

    private JsonObject SetShutter(JsonObject change)
    {
        var target = change["position"]!.GetValue<int>();
        if (target >= 0)
        {
            Entry(replies["Appliance.RollerShutter.Position"]["position"]!, "channel", change["channel"]!)["position"] = target;
        }

        return [];
    }

    private JsonObject SetThermostat(JsonArray changes)
    {
        var answered = new JsonArray();
        foreach (var change in changes.Select(item => item!.AsObject()))
        {
            var mode = Entry(State["thermostat"]!["mode"]!, "channel", change["channel"]!);
            Merge(mode, change);
            var source = mode["mode"]!.GetValue<int>() switch
            {
                0 => "heatTemp",
                1 => "coolTemp",
                2 => "ecoTemp",
                4 => "manualTemp",
                _ => null,
            };
            if (source is not null)
            {
                mode["targetTemp"] = mode[source]!.DeepClone();
            }

            answered.Add(mode.DeepClone());
        }

        return new JsonObject { ["mode"] = answered };
    }

    private JsonObject SetValves(JsonArray changes, Action<JsonObject, JsonObject> apply)
    {
        foreach (var change in changes.Select(item => item!.AsObject()))
        {
            var valve = Entry(replies["Appliance.Hub.Mts100.All"]["all"]!, "id", change["id"]!);
            apply(valve, change);
            var temperature = valve["temperature"]!.AsObject();
            var source = valve["mode"]!["state"]!.GetValue<int>() switch
            {
                0 => "custom",
                1 => "comfort",
                2 => "economy",
                4 => "away",
                _ => null,
            };
            if (source is not null)
            {
                temperature["currentSet"] = temperature[source]!.DeepClone();
            }
        }

        return [];
    }
}
