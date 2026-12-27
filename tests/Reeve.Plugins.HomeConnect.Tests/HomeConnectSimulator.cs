using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.HomeConnect.Tests;

internal sealed record SimulatedRequest(string Host, string Method, string Path, string Body);

internal sealed record SimulatedError(int Status, string Key, string Description, int? RetryAfter = null);

internal sealed class HomeConnectSimulator : IAsyncDisposable
{
    public const string ClientId = "3C1B0A-CLIENT";
    public const string ClientSecret = "f00d-SECRET";
    public const string DeviceCode = "device-code-1";
    public const string UserCode = "ABCD-1234";
    public const string FirstRefreshToken = "refresh-token-0";

    private const string VendorJson = "application/vnd.bsh.sdk.v1+json";

    private readonly WebApplication _app;
    private readonly object _gate = new();
    private readonly List<Channel<string>> _streams = [];
    private readonly List<string> _refreshTokens = [FirstRefreshToken];
    private readonly HashSet<string> _accessTokens = [];
    private readonly CancellationTokenSource _stopping = new();
    private int _tokens;

    private HomeConnectSimulator(WebApplication app) => _app = app;

    public Uri Address { get; private set; } = null!;

    public List<JsonObject> Appliances { get; } = [];

    public HashSet<string> Unlisted { get; } = [];

    public bool ListIsMalformed { get; set; }

    public Dictionary<string, JsonObject> Settings { get; } = [];

    public Dictionary<string, JsonObject> SettingDetails { get; } = [];

    public Dictionary<string, JsonArray> Status { get; } = [];

    public Dictionary<string, JsonObject> Programs { get; } = [];

    public Dictionary<string, JsonObject> ProgramDetails { get; } = [];

    public Dictionary<string, JsonObject> Commands { get; } = [];

    public ConcurrentQueue<SimulatedRequest> Received { get; } = new();

    public Func<SimulatedRequest, SimulatedError?> Fail { get; set; } = _ => null;

    public string? SignInAnswer { get; set; } = "authorization_pending";

    public string? RefreshAnswer { get; set; }

    public bool RefreshIsUnavailable { get; set; }

    public int StreamsOpened { get; private set; }

    public int StreamsOpen
    {
        get
        {
            lock (_gate)
            {
                return _streams.Count;
            }
        }
    }

    public string CurrentRefreshToken
    {
        get
        {
            lock (_gate)
            {
                return _refreshTokens[^1];
            }
        }
    }

    public IEnumerable<SimulatedRequest> Writes => Received.Where(request => request.Method is "PUT" or "DELETE");

    public int Count(string method, string path) => Received.Count(request => request.Method == method && request.Path == path);

    public static async Task<HomeConnectSimulator> StartAsync(params string[] types)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var simulator = new HomeConnectSimulator(builder.Build());
        simulator.Load(types);
        simulator._app.Run(simulator.AnswerAsync);
        await simulator._app.StartAsync();
        simulator.Address = new Uri(simulator._app.Urls.First());
        return simulator;
    }

    public string IdOf(string type) => (string)Appliances.First(appliance => (string?)appliance["type"] == type)["haId"]!;

    public string GrantAccessToken()
    {
        lock (_gate)
        {
            var token = $"access-token-{++_tokens}";
            _accessTokens.Add(token);
            return token;
        }
    }

    public void RevokeAccessTokens()
    {
        lock (_gate)
        {
            _accessTokens.Clear();
        }
    }

    public Task SendAsync(string type, string kind, params (string Key, object? Value)[] items)
    {
        var list = new JsonArray();
        foreach (var (key, value) in items)
        {
            list.Add((JsonNode)new JsonObject
            {
                ["key"] = key, ["timestamp"] = 1766800000, ["level"] = "hint", ["handling"] = "none",
                ["value"] = value is null ? null : JsonSerializer.SerializeToNode(value),
            });
            if (kind == "STATUS")
            {
                Report(type, key, value);
            }
        }

        var data = items.Length == 0 ? "" : new JsonObject { ["items"] = list }.ToJsonString();
        return SendRawAsync($"event: {kind}\ndata: {data}\nid: {IdOf(type)}\n\n");
    }

    private void Report(string type, string key, object? value)
    {
        lock (_gate)
        {
            var status = Status[IdOf(type)];
            var reported = status.OfType<JsonObject>().FirstOrDefault(item => (string?)item["key"] == key);
            if (reported is null)
            {
                status.Add((JsonNode)(reported = new JsonObject { ["key"] = key }));
            }

            reported["value"] = value is null ? null : JsonSerializer.SerializeToNode(value);
        }
    }

    public async Task SendRawAsync(string text)
    {
        List<Channel<string>> streams;
        lock (_gate)
        {
            streams = [.. _streams];
        }

        foreach (var stream in streams)
        {
            await stream.Writer.WriteAsync(text);
        }
    }

    public void CutStreams()
    {
        lock (_gate)
        {
            _streams.ForEach(stream => stream.Writer.TryComplete());
        }
    }

    public JsonObject? Setting(string type, string key) => Setting(Settings[IdOf(type)], key);

    private static JsonObject? Setting(JsonObject settings, string key)
        => settings["settings"]!.AsArray().OfType<JsonObject>().FirstOrDefault(setting => (string?)setting["key"] == key);

    public void SetStatus(string type, string key, object value, string? unit = null)
    {
        var item = new JsonObject { ["key"] = key, ["value"] = JsonSerializer.SerializeToNode(value) };
        if (unit is not null)
        {
            item["unit"] = unit;
        }

        lock (_gate)
        {
            var status = Status[IdOf(type)];
            foreach (var old in status.OfType<JsonObject>().Where(known => (string?)known["key"] == key).ToList())
            {
                status.Remove(old);
            }

            status.Add((JsonNode)item);
        }
    }

    public void SetPrograms(string type, string? selected, string? active, params (string Key, object Value)[] options)
    {
        foreach (var (name, key) in new[] { ("selected", selected), ("active", active) })
        {
            Programs[IdOf(type)].Remove(name);
            if (key is not null)
            {
                Programs[IdOf(type)][name] = new JsonObject
                {
                    ["key"] = key,
                    ["options"] = new JsonArray([.. options.Select(option => (JsonNode)new JsonObject
                    {
                        ["key"] = option.Key, ["value"] = JsonSerializer.SerializeToNode(option.Value),
                    })]),
                };
            }
        }
    }

    private void Load(string[] types)
    {
        static JsonNode Fixture(string name)
            => JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", $"{name}.json")))!;

        var (settings, programs, commands, status) = (Fixture("settings"), Fixture("programs"), Fixture("available_commands"), Fixture("status"));
        foreach (var appliance in Fixture("appliances")["homeappliances"]!.AsArray().OfType<JsonObject>())
        {
            var type = (string)appliance["type"]!;
            if (types.Length > 0 && !types.Contains(type))
            {
                continue;
            }

            var id = (string)appliance["haId"]!;
            Appliances.Add((JsonObject)appliance.DeepClone());
            Settings[id] = settings[type]?["data"]?.DeepClone().AsObject() ?? new JsonObject { ["settings"] = new JsonArray() };
            Status[id] = status["data"]!["status"]!.DeepClone().AsArray();
            if (programs[type]?["data"] is { } offered)
            {
                Programs[id] = offered.DeepClone().AsObject();
                var first = (string)offered["programs"]![0]!["key"]!;
                SetPrograms(type, first, first);
            }

            if (commands[type] is { } available)
            {
                Commands[id] = available.DeepClone().AsObject();
            }
        }
    }

    private async Task AnswerAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body);
        var host = context.Request.Headers["X-Original-Host"].ToString();
        var request = new SimulatedRequest(host, context.Request.Method, context.Request.Path.Value!, await reader.ReadToEndAsync());
        Received.Enqueue(request);
        if (Fail(request) is { } error)
        {
            await FailAsync(context, error);
            return;
        }

        if (request.Path.StartsWith("/security/oauth/", StringComparison.Ordinal))
        {
            await SignInAsync(context, request);
            return;
        }

        var bearer = context.Request.Headers.Authorization.ToString();
        lock (_gate)
        {
            error = bearer.StartsWith("Bearer ", StringComparison.Ordinal) && _accessTokens.Contains(bearer[7..])
                ? null
                : new SimulatedError(401, "invalid_token", "The access token expired");
        }

        if (error is not null)
        {
            await FailAsync(context, error);
        }
        else if (request.Path == "/api/homeappliances/events")
        {
            await StreamAsync(context);
        }
        else if (context.Request.Headers.Accept != VendorJson)
        {
            await FailAsync(context, new SimulatedError(406, "406", "Not acceptable"));
        }
        else if (request.Method == "GET")
        {
            await ReadAsync(context, request.Path);
        }
        else
        {
            await WriteAsync(context, request);
        }
    }

    private async Task SignInAsync(HttpContext context, SimulatedRequest request)
    {
        var form = request.Body.Split('&').Select(pair => pair.Split('='))
            .ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1].Replace('+', ' ')));
        if (form.GetValueOrDefault("client_id") != ClientId)
        {
            await JsonAsync(context, 400, OAuthError("unauthorized_client", "client not registered"));
            return;
        }

        if (request.Path.EndsWith("/device_authorization", StringComparison.Ordinal))
        {
            await JsonAsync(context, form.ContainsKey("scope") ? 200 : 400, new JsonObject
            {
                ["device_code"] = DeviceCode, ["user_code"] = UserCode, ["expires_in"] = 300, ["interval"] = 5,
                ["verification_uri"] = "https://verify.example/device",
                ["verification_uri_complete"] = $"https://verify.example/device?user_code={UserCode}",
            });
            return;
        }

        switch (form["grant_type"])
        {
            case "device_code" when SignInAnswer is { } answer:
                await JsonAsync(context, 400, OAuthError(answer, answer));
                break;
            case "device_code" when form["device_code"] == DeviceCode:
                await JsonAsync(context, 200, Tokens(CurrentRefreshToken));
                break;
            case "refresh_token" when RefreshIsUnavailable:
                await JsonAsync(context, 503, new JsonObject());
                break;
            case "refresh_token" when RefreshAnswer is { } refusal:
                await JsonAsync(context, 400, OAuthError(refusal, "invalid refresh_token"));
                break;
            case "refresh_token" when form.GetValueOrDefault("client_secret") != ClientSecret:
                await JsonAsync(context, 401, OAuthError("invalid_client", "client secret validation failed"));
                break;
            case "refresh_token" when form["refresh_token"] == CurrentRefreshToken:
                string next;
                lock (_gate)
                {
                    next = $"refresh-token-{_refreshTokens.Count}";
                    _refreshTokens.Add(next);
                }

                await JsonAsync(context, 200, Tokens(next));
                break;
            default:
                await JsonAsync(context, 400, OAuthError("invalid_grant", "invalid refresh_token"));
                break;
        }
    }

    private JsonObject Tokens(string refreshToken) => new()
    {
        ["id_token"] = "id-token", ["access_token"] = GrantAccessToken(), ["expires_in"] = 86400,
        ["scope"] = "IdentifyAppliance Monitor Control Settings", ["refresh_token"] = refreshToken, ["token_type"] = "Bearer",
    };

    private static JsonObject OAuthError(string error, string description)
        => new() { ["error"] = error, ["error_description"] = description };

    private async Task StreamAsync(HttpContext context)
    {
        if (context.Request.Headers.Accept != "text/event-stream")
        {
            await FailAsync(context, new SimulatedError(406, "406", "Not acceptable"));
            return;
        }

        var stream = Channel.CreateUnbounded<string>();
        lock (_gate)
        {
            _streams.Add(stream);
            StreamsOpened++;
        }

        try
        {
            using var ended = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stopping.Token);
            context.Response.ContentType = "text/event-stream";
            await context.Response.Body.FlushAsync(ended.Token);
            await foreach (var text in stream.Reader.ReadAllAsync(ended.Token))
            {
                await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(text), ended.Token);
                await context.Response.Body.FlushAsync(ended.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            lock (_gate)
            {
                _streams.Remove(stream);
            }
        }
    }

    private Task ReadAsync(HttpContext context, string path)
    {
        if (path == "/api/homeappliances")
        {
            return DataAsync(context, ListIsMalformed ? new JsonObject() : new JsonObject { ["homeappliances"] = new JsonArray([.. Appliances.Where(appliance => !Unlisted.Contains((string)appliance["type"]!)).Select(appliance => appliance.DeepClone())]) });
        }

        var parts = path.Split('/', 5);
        var id = parts[3];
        if (Appliances.Find(appliance => (string?)appliance["haId"] == id) is not { } known)
        {
            return FailAsync(context, new SimulatedError(404, "SDK.Error.HomeAppliance.NotFound", "No such appliance"));
        }

        var resource = parts.Length > 4 ? parts[4] : "";
        if (resource.Length > 0 && !(bool)known["connected"]!)
        {
            return FailAsync(context, new SimulatedError(
                409, "SDK.Error.HomeAppliance.Connection.Initialization.Failed", "HomeAppliance is offline"));
        }

        var key = resource[(resource.LastIndexOf('/') + 1)..];
        JsonNode? data = resource switch
        {
            "" => known,
            "settings" => Settings[id],
            "status" => new JsonObject { ["status"] = StatusOf(id) },
            "programs" => Programs.GetValueOrDefault(id),
            "commands" => Commands.GetValueOrDefault(id),
            _ when resource.StartsWith("settings/", StringComparison.Ordinal) =>
                SettingDetails.GetValueOrDefault(key) ?? Setting(Settings[id], key),
            _ when resource.StartsWith("status/", StringComparison.Ordinal) =>
                StatusOf(id).OfType<JsonObject>().FirstOrDefault(item => (string?)item["key"] == key),
            _ when resource.StartsWith("programs/available/", StringComparison.Ordinal) => ProgramDetails.GetValueOrDefault(key),
            _ => null,
        };
        return data is null
            ? FailAsync(context, new SimulatedError(404, "SDK.Error.UnsupportedOperation", "Not supported by this appliance"))
            : DataAsync(context, data.DeepClone());
    }

    private JsonArray StatusOf(string id)
    {
        lock (_gate)
        {
            return (JsonArray)Status[id].DeepClone();
        }
    }

    private async Task WriteAsync(HttpContext context, SimulatedRequest request)
    {
        var parts = request.Path.Split('/', 5);
        var type = (string)Appliances.Single(appliance => (string?)appliance["haId"] == parts[3])["type"]!;
        if (request.Method == "DELETE")
        {
            context.Response.StatusCode = parts[4] == "programs/active" ? 204 : 404;
            return;
        }

        var data = JsonNode.Parse(request.Body)?["data"];
        var key = (string?)data?["key"];
        if (context.Request.ContentType?.StartsWith(VendorJson, StringComparison.Ordinal) is not true || key is null
            || (!parts[4].EndsWith(key, StringComparison.Ordinal) && parts[4] is not ("programs/active" or "programs/selected")))
        {
            await FailAsync(context, new SimulatedError(400, "400", "Malformed request"));
            return;
        }

        context.Response.StatusCode = 204;
        await context.Response.CompleteAsync();
        switch (parts[4])
        {
            case "programs/active":
                await SendAsync(type, "NOTIFY", ("BSH.Common.Root.ActiveProgram", key));
                break;
            case "programs/selected":
                await SendAsync(type, "NOTIFY", ("BSH.Common.Root.SelectedProgram", key));
                break;
            case var other when !other.StartsWith("commands/", StringComparison.Ordinal):
                await SendAsync(type, "NOTIFY", (key, data!["value"]!.DeepClone()));
                break;
        }
    }

    private static Task DataAsync(HttpContext context, JsonNode data) => JsonAsync(context, 200, new JsonObject { ["data"] = data.DeepClone() });

    private static Task FailAsync(HttpContext context, SimulatedError error)
    {
        if (error.RetryAfter is { } seconds)
        {
            context.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return JsonAsync(context, error.Status, new JsonObject
        {
            ["error"] = new JsonObject { ["key"] = error.Key, ["description"] = error.Description },
        });
    }

    private static Task JsonAsync(HttpContext context, int status, JsonObject body)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = VendorJson;
        return context.Response.WriteAsync(body.ToJsonString());
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        await _app.DisposeAsync();
        _stopping.Dispose();
    }
}
