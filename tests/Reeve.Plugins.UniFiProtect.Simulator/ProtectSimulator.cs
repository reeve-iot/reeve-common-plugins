using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace Reeve.Plugins.UniFiProtect.Simulator;

public sealed record SimulatedRequest(string Method, string Path, string Body);

public enum PatchAnswer
{
    Normal,
    ConnectionCut,
    GatewayTimeout,
    Unreadable,
    ErrorAsSuccess,
    EchoesTheKey,
}

public sealed class HeldRequests
{
    private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task First => _first.Task;

    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _count;

    public int Count => _count;

    public void Release() => _released.TrySetResult();

    internal void Arrived()
    {
        Interlocked.Increment(ref _count);
        _first.TrySetResult();
    }

    internal Task ReleasedAsync(CancellationToken cancellationToken) => _released.Task.WaitAsync(cancellationToken);
}

public sealed class ProtectSimulator : IAsyncDisposable
{
    public const string Root = "/proxy/protect/integration/v1";
    public const string KeyHeader = "X-API-KEY";

    private const string Cameras = "cameras";
    private const string Devices = "devices";
    private const string ModelKey = "modelKey";

    private static readonly byte[] Jpeg = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQEASABIAAD/2wBDAP//////////////////////////////////////////////////////////////"
      + "////////////////////////wgALCAABAAEBAREA/8QAFBABAAAAAAAAAAAAAAAAAAAAAP/aAAgBAQABPxA=");

    private static readonly Dictionary<string, string[]> Patchable = new()
    {
        [Cameras] = ["name", "osdSettings", "ledSettings", "lcdMessage", "micVolume", "videoMode", "hdrType", "smartDetectSettings"],
        ["lights"] = ["name", "isLightForceEnabled", "lightModeSettings", "lightDeviceSettings"],
        ["sensors"] =
        [
            "name", "lightSettings", "humiditySettings", "temperatureSettings", "motionSettings", "glassBreakSettings",
            "scheduleMode", "armProfileIds", "hasCustomSensitivityWhenArmed", "alarmSettings",
        ],
        ["chimes"] = ["name", "cameraIds", "ringSettings"],
    };

    private static readonly string[] EmptyCollections =
    [
        "speakers", "bridges", "sirens", "relays", "fobs", "alarm-hubs", "link-stations", "arm-profiles",
        "external/arm-profiles", "users", "ulp-users",
    ];

    private readonly object _gate = new();
    private readonly JsonObject _world;
    private readonly List<Subscriber> _subscribers = [];
    private readonly Dictionary<string, JsonObject> _events = [];
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly WebApplication _app;
    private int _eventSequence;
    private int _redirectsFollowed;

    private ProtectSimulator(WebApplication app, JsonObject world, string apiKey, X509Certificate2 certificate)
    {
        (_app, _world, ApiKey) = (app, world, apiKey);
        CertificateSha256 = Convert.ToHexString(SHA256.HashData(certificate.RawData));
    }

    public string ApiKey { get; }

    public string CertificateSha256 { get; }

    public string BaseUrl { get; private set; } = "";

    public bool RefuseEveryKey { get; set; }

    public bool RedirectStreams { get; set; }

    public int RedirectsFollowed => _redirectsFollowed;

    public bool HoldStreams { get; set; }

    public HeldRequests HeldStreams { get; } = new();

    public bool SilentStreams { get; set; }

    public bool HoldLists { get; set; }

    public bool HoldLightReads { get; set; }

    public HeldRequests HeldLightReads { get; } = new();

    public bool PartialEventUpdates { get; set; }

    public PatchAnswer PatchAnswer { get; set; }

    public HeldRequests HeldLists { get; } = new();

    public ConcurrentQueue<SimulatedRequest> Requests { get; } = new();

    private sealed record Subscriber(string Stream, WebSocket Socket, SemaphoreSlim Sending, TaskCompletionSource Closed);

    public static async Task<ProtectSimulator> StartAsync(int port = 0, string apiKey = "simulator-key")
    {
        var certificate = SelfSigned();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.Listen(IPAddress.Loopback, port, listen => listen.UseHttps(certificate)));
        var app = builder.Build();
        var simulator = new ProtectSimulator(app, LoadWorld(), apiKey, certificate);
        simulator.MapRoutes();
        await app.StartAsync();
        simulator.BaseUrl = app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/');
        return simulator;
    }

    private static JsonObject LoadWorld()
    {
        using var stream = typeof(ProtectSimulator).Assembly.GetManifestResourceStream("world.json")!;
        return (JsonObject)JsonNode.Parse(stream)!;
    }

    private static X509Certificate2 SelfSigned()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=protect-simulator", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
    }

    private void MapRoutes()
    {
        _app.UseWebSockets();
        _app.Use(AdmitAsync);
        _app.Map("/elsewhere", () =>
        {
            Interlocked.Increment(ref _redirectsFollowed);
            return Results.NoContent();
        });

        _app.MapGet(Root + "/meta/info", () => Json(new JsonObject
        {
            ["applicationVersion"] = Locked(() => _world["applicationVersion"]!.GetValue<string>()),
        }));
        _app.MapGet(Root + "/nvrs", () => Json(Locked(() => _world["nvrs"]!.DeepClone())));
        foreach (var collection in Patchable.Keys.Concat(["viewers", "liveviews"]))
        {
            _app.MapGet($"{Root}/{collection}", () => Json(Locked(() => _world[collection]!.DeepClone())));
            _app.MapGet($"{Root}/{collection}/{{id}}", (string id) => Locked(() => Find(collection, id)) is { } found
                ? Json(found)
                : NotFound(collection, id));
        }

        foreach (var collection in EmptyCollections)
        {
            _app.MapGet($"{Root}/{collection}", () => Json(new JsonArray()));
        }

        foreach (var collection in Patchable.Keys)
        {
            _app.MapPatch($"{Root}/{collection}/{{id}}", (string id, HttpContext context) => PatchAsync(collection, id, context));
        }

        _app.MapGet(Root + "/cameras/{id}/rtsps-stream", (string id) => Locked(() => _world["rtsps"]![id]?.DeepClone()) is { } streams
            ? Json(streams)
            : NotFound(Cameras, id));
        _app.MapPost(Root + "/cameras/{id}/rtsps-stream", CreateStreamsAsync);
        _app.MapGet(Root + "/cameras/{id}/snapshot", Snapshot);
        _app.Map(Root + "/subscribe/{stream}", SubscribeAsync);

        _app.MapPost("/sim/devices/{collection}/{id}", async (string collection, string id, HttpContext context) =>
        {
            await UpdateDeviceAsync(collection, id, (JsonObject)JsonNode.Parse(await ReadBodyAsync(context))!);
            return Results.NoContent();
        });
        _app.MapPost("/sim/events", async (HttpContext context) =>
        {
            await SendEventAsync((JsonObject)JsonNode.Parse(await ReadBodyAsync(context))!);
            return Results.NoContent();
        });
        _app.MapGet("/sim/requests", () => Json(new JsonArray(Requests
            .Select(request => (JsonNode)new JsonObject
            {
                ["method"] = request.Method, ["path"] = request.Path, ["body"] = request.Body,
            })
            .ToArray())));
    }

    private async Task AdmitAsync(HttpContext context, RequestDelegate next)
    {
        if (context.Request.Path.StartsWithSegments(Root)
            && (RefuseEveryKey || context.Request.Headers[KeyHeader] != ApiKey))
        {
            await Fail(context, 401, "UNAUTHORIZED", "The API key is missing or not valid");
            return;
        }

        if (HoldLists && context.Request.Path == Root + "/" + Cameras)
        {
            HeldLists.Arrived();
            await _stopped.Task.WaitAsync(context.RequestAborted);
            return;
        }

        if (HoldLightReads && IsLightRead(context.Request))
        {
            HeldLightReads.Arrived();
            await HeldLightReads.ReleasedAsync(context.RequestAborted);
        }

        await next(context);
    }

    private static bool IsLightRead(HttpRequest request)
        => request.Method == "GET" && request.Path.StartsWithSegments(Root + "/lights", out var light) && light.HasValue;

    private T Locked<T>(Func<T> read)
    {
        lock (_gate)
        {
            return read();
        }
    }

    private JsonObject? Find(string collection, string id)
        => (_world[collection] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(device => device["id"]?.GetValue<string>() == id)?.DeepClone() as JsonObject;

    private JsonObject? Stored(string collection, string id)
        => (_world[collection] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(device => device["id"]?.GetValue<string>() == id);

    private static IResult Json(JsonNode node, int status = 200)
        => Results.Content(node.ToJsonString(), "application/json", Encoding.UTF8, status);

    private static JsonObject Error(string error, string name) => new() { ["error"] = error, ["name"] = name };

    private static IResult NotFound(string collection, string id)
        => Json(Error($"No entry {id} in {collection}", "NOT_FOUND"), 404);

    private static IResult BadRequest(string reason)
        => Json(Error(reason, "BAD_REQUEST"), 400);

    private static async Task Fail(HttpContext context, int status, string name, string error)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(Error(error, name).ToJsonString(), context.RequestAborted);
    }

    private static async Task<string> ReadBodyAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        return await reader.ReadToEndAsync(context.RequestAborted);
    }

    private async Task<IResult> PatchAsync(string collection, string id, HttpContext context)
    {
        var text = await ReadBodyAsync(context);
        Requests.Enqueue(new SimulatedRequest("PATCH", $"/{collection}/{id}", text));
        if (JsonNode.Parse(text) is not JsonObject change)
        {
            return BadRequest("The body is not an object");
        }

        if (change.Select(member => member.Key).FirstOrDefault(name => !Patchable[collection].Contains(name)) is { } unknown)
        {
            return BadRequest($"Property {unknown} cannot be patched");
        }

        if (Refusal(change) is { } refusal)
        {
            return BadRequest(refusal);
        }

        if (collection == "lights" && change["isLightForceEnabled"] is { } forced)
        {
            change["isLightOn"] = forced.GetValue<bool>();
        }

        if (PatchAnswer == PatchAnswer.EchoesTheKey)
        {
            return BadRequest($"The key {ApiKey} may not do this");
        }

        if (PatchAnswer == PatchAnswer.ErrorAsSuccess)
        {
            return Json(Error("Something went wrong", "API_ERROR"));
        }

        if (await UpdateDeviceAsync(collection, id, change) is not { } updated)
        {
            return NotFound(collection, id);
        }

        switch (PatchAnswer)
        {
            case PatchAnswer.ConnectionCut:
                context.Abort();
                return Results.Empty;
            case PatchAnswer.GatewayTimeout:
                return Results.Text("<html>504</html>", "text/html", Encoding.UTF8, 504);
            case PatchAnswer.Unreadable:
                return Results.Text("<html>", "text/html", Encoding.UTF8, 200);
            default:
                return Json(updated);
        }
    }

    private static string? Refusal(JsonObject change)
    {
        if (change["micVolume"] is { } volume && volume.GetValue<double>() is < 1 or > 100)
        {
            return "micVolume must be between 1 and 100";
        }

        if (change["lightDeviceSettings"]?["ledLevel"] is { } level && level.GetValue<double>() is < 1 or > 6)
        {
            return "ledLevel must be between 1 and 6";
        }

        if (change["hdrType"] is { } hdr && hdr.GetValue<string>() is not ("auto" or "on" or "off"))
        {
            return "hdrType must be auto, on or off";
        }

        return null;
    }

    private async Task<IResult> CreateStreamsAsync(string id, HttpContext context)
    {
        var text = await ReadBodyAsync(context);
        Requests.Enqueue(new SimulatedRequest("POST", $"/cameras/{id}/rtsps-stream", text));
        var created = new JsonObject();
        lock (_gate)
        {
            if (_world["rtsps"]![id] is not JsonObject streams)
            {
                return NotFound(Cameras, id);
            }

            foreach (var quality in (JsonNode.Parse(text)?["qualities"] as JsonArray ?? []).Select(node => node!.GetValue<string>()))
            {
                var address = $"rtsps://127.0.0.1:7441/{Guid.NewGuid():N}?enableSrtp";
                streams[quality] = address;
                created[quality] = address;
            }
        }

        return Json(created);
    }

    private IResult Snapshot(string id)
    {
        var camera = Locked(() => Find(Cameras, id));
        if (camera is null)
        {
            return NotFound(Cameras, id);
        }

        return camera["state"]!.GetValue<string>() == "CONNECTED"
            ? Results.Bytes(Jpeg, "image/jpeg")
            : Json(Error("The camera is offline", "CAMERA_OFFLINE"), 503);
    }

    private async Task SubscribeAsync(string stream, HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest || stream is not (Devices or "events" or "updates"))
        {
            await Fail(context, 400, "BAD_REQUEST", "Not a subscription");
            return;
        }

        if (RedirectStreams)
        {
            context.Response.Redirect("/elsewhere");
            return;
        }

        if (HoldStreams)
        {
            HeldStreams.Arrived();
            await _stopped.Task.WaitAsync(context.RequestAborted);
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var subscriber = new Subscriber(stream, socket, new SemaphoreSlim(1, 1),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_gate)
        {
            _subscribers.Add(subscriber);
        }

        try
        {
            if (SilentStreams)
            {
                await _stopped.Task.WaitAsync(context.RequestAborted);
            }

            var buffer = new byte[1024];
            while (socket.State == WebSocketState.Open)
            {
                var frame = await socket.ReceiveAsync(buffer, context.RequestAborted);
                if (frame.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
        }
        finally
        {
            lock (_gate)
            {
                _subscribers.Remove(subscriber);
            }

            subscriber.Closed.TrySetResult();
        }
    }

    public int SubscriberCount(string stream) => Locked(() => _subscribers.Count(subscriber => subscriber.Stream == stream));

    private async Task BroadcastAsync(string stream, JsonObject message)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        foreach (var subscriber in Locked(() => _subscribers.Where(s => s.Stream == stream || s.Stream == "updates").ToList()))
        {
            await subscriber.Sending.WaitAsync();
            try
            {
                if (subscriber.Socket.State == WebSocketState.Open)
                {
                    await subscriber.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
                }
            }
            catch (WebSocketException)
            {
            }
            finally
            {
                subscriber.Sending.Release();
            }
        }
    }

    public async Task<JsonObject?> UpdateDeviceAsync(string collection, string id, JsonObject change)
    {
        JsonObject? updated;
        string modelKey;
        lock (_gate)
        {
            if (Stored(collection, id) is not { } stored)
            {
                return null;
            }

            Merge(stored, change);
            updated = (JsonObject)stored.DeepClone();
            modelKey = stored[ModelKey]!.GetValue<string>();
        }

        var item = (JsonObject)change.DeepClone();
        item["id"] = id;
        item[ModelKey] = modelKey;
        await BroadcastAsync(Devices, new JsonObject { ["type"] = "update", ["item"] = item });
        return updated;
    }

    public async Task AddDeviceAsync(string collection, JsonObject device)
    {
        lock (_gate)
        {
            ((JsonArray)_world[collection]!).Add(device.DeepClone());
        }

        await BroadcastAsync(Devices, new JsonObject { ["type"] = "add", ["item"] = device.DeepClone() });
    }

    public async Task RemoveDeviceAsync(string collection, string id)
    {
        string modelKey;
        lock (_gate)
        {
            var stored = Stored(collection, id) ?? throw new InvalidOperationException($"No {id} in {collection}.");
            modelKey = stored[ModelKey]!.GetValue<string>();
            ((JsonArray)_world[collection]!).Remove(stored);
        }

        await BroadcastAsync(Devices, new JsonObject
        {
            ["type"] = "remove",
            ["item"] = new JsonObject { ["id"] = id, [ModelKey] = modelKey },
        });
    }

    public Task SendEventAsync(JsonObject message) => BroadcastAsync("events", (JsonObject)message.DeepClone());

    public async Task<string> StartEventAsync(string type, string deviceId, params string[] smartDetectTypes)
    {
        var id = $"67a0000000000000000{Interlocked.Increment(ref _eventSequence):x5}";
        var item = new JsonObject
        {
            ["id"] = id,
            [ModelKey] = "event",
            ["type"] = type,
            ["start"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["device"] = deviceId,
        };
        if (type.StartsWith("smart", StringComparison.Ordinal))
        {
            item["smartDetectTypes"] = new JsonArray(smartDetectTypes.Select(name => (JsonNode)name).ToArray());
        }

        lock (_gate)
        {
            _events[id] = (JsonObject)item.DeepClone();
        }

        await SendEventAsync(new JsonObject { ["type"] = "add", ["item"] = item });
        return id;
    }

    public Task UpdateEventAsync(string id, JsonObject fields)
    {
        var item = Locked(() =>
        {
            Merge(_events[id], fields);
            var update = (JsonObject)(PartialEventUpdates ? fields : _events[id]).DeepClone();
            update["id"] = id;
            update[ModelKey] = "event";
            return update;
        });
        return SendEventAsync(new JsonObject { ["type"] = "update", ["item"] = item });
    }

    public Task EndEventAsync(string id)
        => UpdateEventAsync(id, new JsonObject { ["end"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });

    public async Task DropSubscribersAsync()
    {
        var dropped = Locked(() => _subscribers.ToList());
        foreach (var subscriber in dropped)
        {
            subscriber.Socket.Abort();
        }

        await Task.WhenAll(dropped.Select(subscriber => subscriber.Closed.Task));
    }

    private static void Merge(JsonObject target, JsonObject change)
    {
        foreach (var (name, value) in change)
        {
            if (value is JsonObject changed && target[name] is JsonObject existing)
            {
                Merge(existing, changed);
            }
            else
            {
                target[name] = value?.DeepClone();
            }
        }
    }

    public Task WaitForShutdownAsync() => _app.WaitForShutdownAsync();

    public async ValueTask DisposeAsync()
    {
        _stopped.TrySetResult();
        HeldLightReads.Release();
        foreach (var subscriber in Locked(() => _subscribers.ToList()))
        {
            subscriber.Socket.Abort();
        }

        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
