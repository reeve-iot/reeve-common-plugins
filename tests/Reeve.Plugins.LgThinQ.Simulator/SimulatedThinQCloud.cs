using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;

namespace Reeve.Plugins.LgThinQ.Simulator;

public sealed record SimulatedCall(string Method, string Path, string? Body, string ClientId);

public sealed class SimulatedThinQCloud : HttpMessageHandler, IAsyncDisposable
{
    public const string AccessToken = "simulated-access-token";
    public const string ApiKey = "simulated-api-key";
    public const string Country = "PL";

    private const string Devices = "devices";

    private readonly Lock gate = new();
    private readonly List<SimulatedCall> calls = [];
    private readonly HashSet<string> registeredClients = [];

    public event Action? Changed;

    public List<SimulatedAppliance> Appliances { get; } = [];

    public SimulatedPushServer Push { get; } = new();

    public HashSet<string> EventSubscriptions { get; } = [];

    public HashSet<string> PushSubscriptions { get; } = [];

    public IReadOnlyCollection<string> RegisteredClients => registeredClients;

    public Func<SimulatedCall, string?> ErrorFor { get; set; } = _ => null;

    public Func<SimulatedCall, Task> Delay { get; set; } = _ => Task.CompletedTask;

    public bool Unreachable { get; set; }

    public bool PublishesReports { get; set; } = true;

    public IReadOnlyList<SimulatedCall> Calls()
    {
        lock (gate)
        {
            return [.. calls];
        }
    }

    public IReadOnlyList<JsonNode> Controls() =>
        [.. Calls().Where(call => call.Path.EndsWith("/control", StringComparison.Ordinal)).Select(call => JsonNode.Parse(call.Body!)!)];

    public Task ReportAsync(SimulatedAppliance appliance, JsonNode report) => Push.PublishAsync(new JsonObject
    {
        ["pushType"] = "DEVICE_STATUS",
        ["serviceId"] = "simulated",
        ["deviceId"] = appliance.Id,
        ["deviceType"] = appliance.Type,
        ["report"] = report.DeepClone(),
    }.ToJsonString());

    public Task NotifyAsync(SimulatedAppliance appliance, string code) => Push.PublishAsync(new JsonObject
    {
        ["pushType"] = "DEVICE_PUSH",
        ["deviceId"] = appliance.Id,
        ["deviceType"] = appliance.Type,
        ["pushCode"] = code,
    }.ToJsonString());

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await Push.DisposeAsync();
        Dispose();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Unreachable)
        {
            throw new HttpRequestException("The simulated cloud is unreachable.");
        }

        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var call = new SimulatedCall(request.Method.Method, request.RequestUri!.PathAndQuery, body, Header(request, "x-client-id"));
        var injected = ErrorFor(call);
        lock (gate)
        {
            calls.Add(call);
        }

        Changed?.Invoke();
        await Delay(call).WaitAsync(cancellationToken);
        var (status, answer) = HeaderRefusal(request) is { } refused ? Error(refused)
            : injected is not null ? Error(injected)
            : await RouteAsync(call, request.RequestUri);
        Changed?.Invoke();
        return new HttpResponseMessage(status) { Content = new StringContent(answer.ToJsonString(), Encoding.UTF8, "application/json") };
    }

    private static string Header(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out var values) ? values.Single() : string.Empty;

    private static string? HeaderRefusal(HttpRequestMessage request)
    {
        if (request.RequestUri!.Host != "api-eic.lgthinq.com" || Header(request, "x-country") != Country)
        {
            return "1310";
        }

        if (Header(request, "x-api-key") != ApiKey)
        {
            return "1301";
        }

        if (request.Headers.Authorization?.ToString() != $"Bearer {AccessToken}")
        {
            return "1103";
        }

        return Header(request, "x-message-id").Length != 22 || Header(request, "x-client-id").Length == 0
            || Header(request, "x-service-phase") != "OP"
            ? "1216"
            : null;
    }

    private async Task<(HttpStatusCode, JsonNode)> RouteAsync(SimulatedCall call, Uri uri)
    {
        var segments = uri.AbsolutePath.Trim('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
        return (call.Method, segments) switch
        {
            ("GET", [Devices]) => Ok(new JsonArray([.. Appliances.Select(appliance => appliance.Listing)])),
            ("GET", ["route"]) => Ok(new JsonObject { ["apiServer"] = "https://api-eic.lgthinq.com", ["mqttServer"] = Push.Address }),
            ("POST", ["client"]) => Register(call),
            ("DELETE", ["client"]) => registeredClients.Remove(call.ClientId) ? Ok(new JsonObject()) : Error("1202"),
            ("POST", ["client", "certificate"]) => Certificate(call),
            ("GET", [Devices, "energy", var id, "profile"]) => For(id, appliance => Ok(appliance.EnergyProfile.DeepClone())),
            ("GET", [Devices, "energy", var id, "usage"]) => For(id, appliance => Usage(appliance, uri)),
            ("GET", [Devices, var id, "profile"]) => For(id, appliance => Ok(appliance.Profile.DeepClone())),
            ("GET", [Devices, var id, "state"]) => For(id, appliance => appliance.Connected ? Ok(appliance.State.DeepClone()) : Error("1222")),
            ("POST", [Devices, var id, "control"]) => await ControlAsync(id, call),
            ("POST", ["push", var id, "subscribe"]) => PushSubscriptions.Add(id) ? Ok(new JsonObject()) : Error("1207"),
            ("POST", ["event", var id, "subscribe"]) => SubscribeEvents(id, call),
            _ => Error("1000"),
        };
    }

    private (HttpStatusCode, JsonNode) Register(SimulatedCall call)
    {
        var body = JsonNode.Parse(call.Body!)!;
        if ((string?)body["type"] != "MQTT" || (string?)body["service-code"] != "SVC202" || (string?)body["device-type"] != "607")
        {
            return Error("1102");
        }

        registeredClients.Add(call.ClientId);
        return Ok(new JsonObject());
    }

    private (HttpStatusCode, JsonNode) Certificate(SimulatedCall call) =>
        registeredClients.Contains(call.ClientId)
            ? Ok(new JsonObject
            {
                ["resultCode"] = "0000",
                ["result"] = new JsonObject
                {
                    ["certificatePem"] = SimulatedPushServer.IssueCertificate((string)JsonNode.Parse(call.Body!)!["csr"]!),
                    ["subscriptions"] = new JsonArray(Push.Topic),
                },
            })
            : Error("1202");

    private (HttpStatusCode, JsonNode) SubscribeEvents(string id, SimulatedCall call)
    {
        var expiry = JsonNode.Parse(call.Body!)!["expire"]!;
        if ((string?)expiry["unit"] != "HOUR" || (int)expiry["timer"]! is < 1 or > 24)
        {
            return Error("1102");
        }

        EventSubscriptions.Add(id);
        return Ok(new JsonObject());
    }

    private static (HttpStatusCode, JsonNode) Usage(SimulatedAppliance appliance, Uri uri)
    {
        var query = HttpUtility.ParseQueryString(uri.Query);
        var from = query["startDate"]!;
        if (query["property"] != "energyUsage" || from.Length != (query["period"] == "DAILY" ? 8 : 6) || query["endDate"] != from)
        {
            return Error("1102");
        }

        var data = new JsonArray([.. appliance.Usage
            .Where(entry => entry.Key == from)
            .Select(entry => (JsonNode)new JsonObject { ["energyUsage"] = entry.Value, ["usedDate"] = entry.Key })]);
        return Ok(new JsonObject { ["resultCode"] = "0000", ["result"] = new JsonObject { ["dataList"] = data } });
    }

    private async Task<(HttpStatusCode, JsonNode)> ControlAsync(string id, SimulatedCall call)
    {
        if (Appliances.Find(appliance => appliance.Id == id) is not { } target)
        {
            return Error("1205");
        }

        var (error, report) = target.Control(JsonNode.Parse(call.Body!)!.AsObject());
        if (error is not null)
        {
            return Error(error);
        }

        if (PublishesReports)
        {
            await ReportAsync(target, report!);
        }

        return Ok(new JsonObject());
    }

    private (HttpStatusCode, JsonNode) For(string id, Func<SimulatedAppliance, (HttpStatusCode, JsonNode)> answer) =>
        Appliances.Find(appliance => appliance.Id == id) is { } found ? answer(found) : Error("1205");

    private static (HttpStatusCode, JsonNode) Ok(JsonNode response) =>
        (HttpStatusCode.OK, new JsonObject { ["messageId"] = "simulated", ["timestamp"] = "2024-10-10T00:00:00", ["response"] = response });

    private static (HttpStatusCode, JsonNode) Error(string code) => code == "unreadable"
        ? (HttpStatusCode.BadGateway, JsonValue.Create("bad gateway"))
        : code == "forbidden" ? (HttpStatusCode.Forbidden, new JsonObject { ["message"] = "Forbidden" })
        : (HttpStatusCode.BadRequest, new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = $"Simulated error {code}" } });
}
