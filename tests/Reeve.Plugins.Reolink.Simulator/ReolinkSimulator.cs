using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace Reeve.Plugins.Reolink.Simulator;

public sealed class ReolinkSimulator : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly Lock _gate = new();
    private readonly HashSet<string> _tokens = [];
    private readonly ConcurrentQueue<ReceivedCommand> _received = new();
    private int _tokenCounter;

    private ReolinkSimulator(SimulatedDevice device, WebApplication app) => (Device, _app) = (device, app);

    public SimulatedDevice Device { get; private set; }

    public Uri BaseAddress { get; private set; } = null!;

    public int LoginCount { get; private set; }

    public int LogoutCount { get; private set; }

    public bool Unresponsive { get; set; }

    public bool AnswersLogoutWithText { get; set; }

    public ConcurrentDictionary<string, int> FailingCommands { get; } = new();

    public string? LosesTheAnswerTo { get; set; }

    public bool AnswersThroughABrokenGateway { get; set; }

    public Func<string, Task>? BeforeAnswer { get; set; }

    public int OpenSessions
    {
        get
        {
            lock (_gate)
            {
                return _tokens.Count;
            }
        }
    }

    public int? RefusesLoginsWith { get; set; }

    public int? LosesTheSessionAfter { get; set; }

    public string? MalformedCommand { get; set; }

    public Func<Task>? BeforeChange { get; set; }

    public IReadOnlyList<ReceivedCommand> Received => [.. _received];

    public event Action<ReceivedCommand>? CommandReceived;

    public static async Task<ReolinkSimulator> StartAsync(SimulatedDevice device, int port = 0, string bind = "127.0.0.1")
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://{bind}:{port}");
        var app = builder.Build();
        var simulator = new ReolinkSimulator(device, app);
        app.MapPost("/cgi-bin/api.cgi", simulator.HandleApiAsync);
        app.MapPost("/sim/state", simulator.HandleControlAsync);
        app.MapGet("/sim/received", simulator.HandleReceived);
        await app.StartAsync().ConfigureAwait(false);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        simulator.BaseAddress = new Uri(address);
        return simulator;
    }

    public Task WaitForShutdownAsync() => _app.WaitForShutdownAsync();

    public void ExpireSessions()
    {
        lock (_gate)
        {
            _tokens.Clear();
        }
    }

    public void Replace(SimulatedDevice device, bool acceptsTheOldSessions = false)
    {
        lock (_gate)
        {
            Device = device;
            if (!acceptsTheOldSessions)
            {
                _tokens.Clear();
            }
        }
    }

    public void Change(Action<SimulatedDevice> change)
    {
        lock (_gate)
        {
            change(Device);
        }
    }

    public T Read<T>(Func<SimulatedDevice, T> read)
    {
        lock (_gate)
        {
            return read(Device);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
    }

    private async Task HandleApiAsync(HttpContext context)
    {
        if (Unresponsive)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        JsonArray? commands;
        try
        {
            commands = (await JsonNode.ParseAsync(context.Request.Body).ConfigureAwait(false)) as JsonArray;
        }
        catch (JsonException)
        {
            commands = null;
        }

        if (BeforeChange is { } beforeChange && context.Request.Query["cmd"].ToString().StartsWith("Set", StringComparison.Ordinal))
        {
            await beforeChange().ConfigureAwait(false);
        }

        var replies = new JsonArray();
        if (commands is null)
        {
            replies.Add(Failure("Unknown", -4, "parameters error"));
        }
        else
        {
            var token = context.Request.Query["token"].ToString();
            lock (_gate)
            {
                foreach (var command in commands.OfType<JsonObject>())
                {
                    if (replies.Count > 0 && replies.Count == LosesTheSessionAfter)
                    {
                        _tokens.Clear();
                    }

                    replies.Add(Answer(command, token));
                }
            }
        }

        var first = context.Request.Query["cmd"].ToString();
        if (first == LosesTheAnswerTo)
        {
            if (AnswersThroughABrokenGateway)
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }

            context.Abort();
            return;
        }

        if (BeforeAnswer is { } beforeAnswer)
        {
            await beforeAnswer(first).ConfigureAwait(false);
        }

        context.Response.ContentType = "text/html";
        if (AnswersLogoutWithText && context.Request.Query["cmd"] == "Logout")
        {
            await context.Response.WriteAsync("9f3k2l").ConfigureAwait(false);
            return;
        }

        await context.Response.WriteAsync(replies.ToJsonString()).ConfigureAwait(false);
    }

    private JsonObject Answer(JsonObject command, string token)
    {
        var name = command["cmd"]?.GetValue<string>() ?? "Unknown";
        var action = command["action"]?.GetValue<int>() ?? 0;
        var param = command["param"] as JsonObject ?? [];
        var received = new ReceivedCommand(name, param.ToJsonString());
        _received.Enqueue(received);
        CommandReceived?.Invoke(received);

        if (name == "Login")
        {
            return Login(param);
        }

        if (!_tokens.Contains(token))
        {
            return Failure(name, -6, "please login first");
        }

        if (name == "Logout")
        {
            _tokens.Remove(token);
            LogoutCount++;
            return Done(name);
        }

        if (FailingCommands.TryGetValue(name, out var code))
        {
            return Failure(name, code, "failed");
        }

        if (name == MalformedCommand)
        {
            return new JsonObject { ["cmd"] = name, ["code"] = 0, ["value"] = new JsonObject { ["ZoomFocus"] = new JsonArray() } };
        }

        return DeviceCommands.Answer(Device, name, action, param) ?? Failure(name, -9, "not support");
    }

    private JsonObject Login(JsonObject param)
    {
        if (RefusesLoginsWith is { } code)
        {
            return Failure("Login", code, "refused");
        }

        var user = param["User"] as JsonObject;
        if (user?["userName"]?.GetValue<string>() != Device.Username
            || user["password"]?.GetValue<string>() != Device.Password)
        {
            return Failure("Login", -7, "login failed");
        }

        var token = $"simtoken{Interlocked.Increment(ref _tokenCounter):x8}";
        _tokens.Add(token);
        LoginCount++;
        return new JsonObject
        {
            ["cmd"] = "Login",
            ["code"] = 0,
            ["value"] = new JsonObject { ["Token"] = new JsonObject { ["leaseTime"] = 3600, ["name"] = token } },
        };
    }

    private async Task HandleControlAsync(HttpContext context)
    {
        var body = (await JsonNode.ParseAsync(context.Request.Body).ConfigureAwait(false)) as JsonObject ?? [];
        var index = body["channel"]?.GetValue<int>() ?? 0;
        lock (_gate)
        {
            var channel = Device.Channels.First(c => c.Index == index);
            if (body["motion"] is { } motion) channel.Motion = motion.GetValue<bool>();
            if (body["visitor"] is { } visitor) channel.VisitorPressed = visitor.GetValue<bool>();
            if (body["online"] is { } online) channel.Online = online.GetValue<bool>();
            if (body["ai"] is JsonObject ai)
            {
                foreach (var (key, value) in ai)
                {
                    if (value!.GetValue<bool>()) channel.ActiveAi.Add(key);
                    else channel.ActiveAi.Remove(key);
                }
            }
        }

        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private IResult HandleReceived() =>
        Results.Text(JsonSerializer.Serialize(_received.Select(r => $"{r.Command} {r.Param}").ToArray()), "application/json");

    internal static JsonObject Done(string name) => new()
    {
        ["cmd"] = name,
        ["code"] = 0,
        ["value"] = new JsonObject { ["rspCode"] = 200 },
    };

    internal static JsonObject Failure(string name, int rspCode, string detail) => new()
    {
        ["cmd"] = name,
        ["code"] = 1,
        ["error"] = new JsonObject { ["detail"] = detail, ["rspCode"] = rspCode },
    };
}

public sealed record ReceivedCommand(string Command, string Param);
