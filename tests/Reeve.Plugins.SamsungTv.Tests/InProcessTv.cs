using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Plugins.SamsungTv.Scenarios;
using Xunit;

namespace Reeve.Plugins.SamsungTv.Tests;

public sealed class InProcessTv : ISimulatedTv, IAsyncLifetime
{
    private const string RenderingControl = "urn:schemas-upnp-org:service:RenderingControl:1";

    private readonly Lock gate = new();
    private readonly List<WebSocket> sockets = [];
    private readonly UdpClient wake = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly CancellationTokenSource stop = new();
    private JsonObject settings = Defaults();
    private JsonArray keys = [];
    private JsonArray launched = [];
    private JsonArray clients = [];
    private JsonArray wakePackets = [];
    private WebApplication? app;
    private Task wakeLoop = Task.CompletedTask;
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool artMode;
    private int heldPresses;
    private int tokenCounter;
    private int connections;
    private int plainConnections;

    public string Host => "127.0.0.1";
    public int PlainPort { get; private set; }
    public int TlsPort { get; private set; }
    public int RendererPort { get; private set; }
    public int WakePort => ((IPEndPoint)wake.Client.LocalEndPoint!).Port;

    private static JsonObject Defaults() => new()
    {
        ["name"] = "[TV] Living room",
        ["model_name"] = "QE55Q80RATXXH",
        ["device_id"] = "uuid:6a1c2f0e-5b1d-4c3a-9d2e-0123456789ab",
        ["wifi_mac"] = "aa:bb:cc:dd:ee:01",
        ["token_auth"] = true,
        ["tls_remote"] = true,
        ["remote_in_standby"] = false,
        ["upnp_in_standby"] = false,
        ["device_info_status"] = 200,
        ["power_off_at_press"] = 0,
        ["drop_at_press"] = 0,
        ["deaf"] = false,
        ["reports_power_state"] = true,
        ["frame"] = false,
        ["power"] = "on",
        ["pairing"] = "accept",
        ["pairing_delay"] = 0.05,
        ["pairing_timeout"] = 2.0,
        ["tokens"] = new JsonArray(),
        ["apps_supported"] = true,
        ["apps"] = new JsonArray(
            new JsonObject { ["appId"] = "3201907018807", ["app_type"] = 2, ["name"] = "Netflix" },
            new JsonObject { ["appId"] = "111299001912", ["app_type"] = 2, ["name"] = "YouTube" },
            new JsonObject { ["appId"] = "org.tizen.browser", ["app_type"] = 4, ["name"] = "Internet" }),
        ["volume"] = 10,
        ["muted"] = false,
        ["upnp"] = true,
    };

    public async ValueTask InitializeAsync()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=SmartViewSDK", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var served = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            options.Listen(IPAddress.Loopback, 0);
            options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(served));
        });
        app = builder.Build();
        app.UseWebSockets();
        app.MapGet("/api/v2/", DeviceInfo);
        app.Map("/api/v2/channels/samsung.remote.control", RemoteControlAsync);
        app.MapGet("/dmr", Description);
        app.MapGet("/RenderingControl_1.xml", Scpd);
        app.MapPost("/upnp/control/RenderingControl1", async context => await (await ControlAsync(context)).ExecuteAsync(context));
        await app.StartAsync();

        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses
            .Select(a => new Uri(a)).ToList();
        TlsPort = addresses.Single(a => a.Scheme == Uri.UriSchemeHttps).Port;
        var plain = addresses.Where(a => a.Scheme == Uri.UriSchemeHttp).Select(a => a.Port).ToList();
        PlainPort = plain[0];
        RendererPort = plain[1];
        wakeLoop = Task.Run(ListenForWakeAsync);
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        wake.Dispose();
        await wakeLoop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        CloseSockets();
        if (app is not null) await app.DisposeAsync();
        stop.Dispose();
    }

    public Task StartTestAsync()
    {
        CloseSockets();
        lock (gate)
        {
            settings = Defaults();
            keys = [];
            launched = [];
            clients = [];
            wakePackets = [];
            artMode = false;
            heldPresses = 0;
            connections = 0;
            plainConnections = 0;
        }
        return Task.CompletedTask;
    }

    public Task<JsonObject> SetAsync(JsonObject changes)
    {
        var off = false;
        lock (gate)
        {
            foreach (var (name, value) in changes)
            {
                if (!settings.ContainsKey(name)) throw new ArgumentException($"The TV has no setting '{name}'.");
                settings[name] = value?.DeepClone();
            }
            off = !IsOn;
        }
        if (off) CloseSockets();
        return StateAsync();
    }

    public Task<JsonObject> StateAsync()
    {
        lock (gate)
        {
            return Task.FromResult(new JsonObject
            {
                ["settings"] = settings.DeepClone(),
                ["keys"] = keys.DeepClone(),
                ["launched"] = launched.DeepClone(),
                ["clients"] = clients.DeepClone(),
                ["wakePackets"] = wakePackets.DeepClone(),
                ["artMode"] = artMode,
                ["connections"] = connections,
                ["plainConnections"] = plainConnections,
            });
        }
    }

    public async Task<JsonObject> StateWhenAsync(string reached, int count)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            Task next;
            lock (gate)
            {
                var done = reached == "idle" ? clients.Count == 0 : Counted(reached).Count >= count;
                if (done || deadline.IsCancellationRequested) break;
                next = changed.Task;
            }
            await next.WaitAsync(deadline.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        return await StateAsync();
    }

    private JsonArray Counted(string name) => name switch
    {
        "keys" => keys,
        "launched" => launched,
        "wakePackets" => wakePackets,
        _ => throw new ArgumentException($"The TV counts no '{name}'."),
    };

    private void Changed()
    {
        TaskCompletionSource previous;
        lock (gate)
        {
            previous = changed;
            changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        previous.TrySetResult();
    }

    private bool IsOn => Text("power") == "on";

    private string Text(string name) => settings[name]!.GetValue<string>();

    private bool Flag(string name) => settings[name]!.GetValue<bool>();

    private IResult DeviceInfo(HttpContext context)
    {
        lock (gate)
        {
            if (!IsOn && !Flag("reports_power_state"))
            {
                context.Abort();
                return Results.Empty;
            }
            if (settings["device_info_status"]!.GetValue<int>() is not 200 and var status) return Results.StatusCode(status);
            var device = new JsonObject
            {
                ["FrameTVSupport"] = Flag("frame") ? "true" : "false",
                ["TokenAuthSupport"] = Flag("token_auth") ? "true" : "false",
                ["duid"] = Text("device_id"),
                ["id"] = Text("device_id"),
                ["modelName"] = Text("model_name"),
                ["name"] = Text("name"),
                ["type"] = "Samsung SmartTV",
                ["wifiMac"] = Text("wifi_mac"),
            };
            if (Flag("reports_power_state")) device["PowerState"] = Text("power");
            var body = new JsonObject { ["device"] = device, ["id"] = Text("device_id"), ["name"] = Text("name"), ["version"] = "2.0.25" };
            return Results.Text(body.ToJsonString(), "application/json");
        }
    }

    private async Task RemoteControlAsync(HttpContext context)
    {
        bool on;
        bool deaf;
        lock (gate)
        {
            connections++;
            if (!context.Request.IsHttps) plainConnections++;
            deaf = Flag("deaf");
            on = (IsOn || Flag("remote_in_standby")) && (!context.Request.IsHttps || Flag("tls_remote"));
        }
        if (!on || !context.WebSockets.IsWebSocketRequest)
        {
            context.Abort();
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var issued = await AdmitAsync(context, socket);
        if (issued is null)
        {
            await CloseAsync(socket);
            return;
        }

        var id = Guid.NewGuid().ToString();
        var name = Encoding.UTF8.GetString(Convert.FromBase64String(context.Request.Query["name"].ToString()));
        var client = new JsonObject { ["id"] = id, ["name"] = name, ["tls"] = context.Request.IsHttps, ["token"] = context.Request.Query["token"].ToString() };
        lock (gate)
        {
            clients.Add(client);
            sockets.Add(socket);
        }
        var data = new JsonObject { ["id"] = id, ["clients"] = new JsonArray() };
        if (issued.Length > 0) data["token"] = issued;
        try
        {
            await SendAsync(socket, new JsonObject { ["event"] = "ms.channel.connect", ["data"] = data });
            if (deaf)
            {
                using var gone = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stop.Token);
                await Task.Delay(Timeout.InfiniteTimeSpan, gone.Token);
            }
            await ReceiveAsync(socket);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            lock (gate)
            {
                clients.Remove(client);
                sockets.Remove(socket);
            }
            Changed();
        }
    }

    private async Task<string?> AdmitAsync(HttpContext context, WebSocket socket)
    {
        string pairing;
        double delay;
        double timeout;
        lock (gate)
        {
            if (!Flag("token_auth")) return "";
            var token = context.Request.Query["token"].ToString();
            if (context.Request.IsHttps && token.Length > 0 && settings["tokens"]!.AsArray().Any(t => t!.GetValue<string>() == token)) return "";
            pairing = context.Request.IsHttps ? Text("pairing") : "deny";
            delay = settings["pairing_delay"]!.GetValue<double>();
            timeout = settings["pairing_timeout"]!.GetValue<double>();
        }

        if (pairing == "accept")
        {
            await Task.Delay(TimeSpan.FromSeconds(delay), stop.Token);
            lock (gate)
            {
                var issued = (10000000 + ++tokenCounter).ToString(System.Globalization.CultureInfo.InvariantCulture);
                settings["tokens"]!.AsArray().Add(issued);
                return issued;
            }
        }
        if (pairing == "deny")
        {
            await SendAsync(socket, new JsonObject { ["event"] = "ms.channel.unauthorized" });
            return null;
        }
        await Task.Delay(TimeSpan.FromSeconds(timeout), stop.Token);
        await SendAsync(socket, new JsonObject { ["event"] = "ms.channel.timeOut" });
        return null;
    }

    private async Task ReceiveAsync(WebSocket socket)
    {
        var buffer = new byte[16 * 1024];
        while (socket.State is WebSocketState.Open)
        {
            var received = await socket.ReceiveAsync(buffer.AsMemory(), stop.Token);
            if (received.MessageType is WebSocketMessageType.Close) return;
            var message = JsonNode.Parse(Encoding.UTF8.GetString(buffer, 0, received.Count))!;
            var parameters = message["params"];
            var remote = parameters is null ? null : parameters["TypeOfRemote"]?.GetValue<string>();
            switch (message["method"]?.GetValue<string>())
            {
                case "ms.remote.control" when remote == "SendRemoteKey":
                    if (PressKey(parameters!["Cmd"]!.GetValue<string>(), parameters["DataOfCmd"]!.GetValue<string>())) CloseSockets();
                    break;
                case "ms.channel.emit":
                    await EmitAsync(socket, parameters!);
                    break;
                default:
                    await SendAsync(socket, new JsonObject { ["event"] = "ms.error", ["data"] = new JsonObject { ["message"] = "unrecognized method value" } });
                    break;
            }
            Changed();
        }
    }

    private async Task EmitAsync(WebSocket socket, JsonNode parameters)
    {
        JsonObject? answer = null;
        lock (gate)
        {
            switch (parameters["event"]?.GetValue<string>())
            {
                case "ed.installedApp.get" when Flag("apps_supported"):
                    answer = new JsonObject
                    {
                        ["event"] = "ed.installedApp.get",
                        ["from"] = "host",
                        ["data"] = new JsonObject { ["data"] = settings["apps"]!.DeepClone() },
                    };
                    break;
                case "ed.apps.launch":
                    launched.Add(parameters["data"]!.DeepClone());
                    break;
            }
        }
        if (answer is not null) await SendAsync(socket, answer);
    }

    private bool PressKey(string command, string key)
    {
        lock (gate)
        {
            keys.Add(new JsonObject { ["cmd"] = command, ["key"] = key });
            if (key != "KEY_POWER") return false;
            if (!Flag("frame"))
            {
                if (command == "Click") settings["power"] = "standby";
                return command == "Click";
            }
            if (command == "Press" && ++heldPresses == settings["power_off_at_press"]!.GetValue<int>())
            {
                settings["power"] = "standby";
                return true;
            }
            if (command == "Press" && heldPresses == settings["drop_at_press"]!.GetValue<int>()) return true;
            if (command != "Release") return false;
            var held = heldPresses;
            heldPresses = 0;
            if (held < 30)
            {
                artMode = !artMode;
                return false;
            }
            settings["power"] = "standby";
            return true;
        }
    }

    private IResult Description(HttpContext context)
    {
        if (!RendererAnswers(context)) return Results.Empty;
        return Results.Text(
            "<?xml version=\"1.0\"?><root xmlns=\"urn:schemas-upnp-org:device-1-0\"><device>" +
            "<deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType><serviceList><service>" +
            $"<serviceType>{RenderingControl}</serviceType><controlURL>/upnp/control/RenderingControl1</controlURL>" +
            "<SCPDURL>/RenderingControl_1.xml</SCPDURL></service></serviceList></device></root>", "text/xml");
    }

    private IResult Scpd(HttpContext context)
    {
        if (!RendererAnswers(context)) return Results.Empty;
        return Results.Text(
            "<?xml version=\"1.0\"?><scpd xmlns=\"urn:schemas-upnp-org:service-1-0\"><serviceStateTable><stateVariable>" +
            "<name>Volume</name><allowedValueRange><minimum>0</minimum><maximum>100</maximum></allowedValueRange>" +
            "</stateVariable></serviceStateTable></scpd>", "text/xml");
    }

    private async Task<IResult> ControlAsync(HttpContext context)
    {
        if (!RendererAnswers(context)) return Results.Empty;
        using var reader = new StreamReader(context.Request.Body);
        var envelope = XDocument.Parse(await reader.ReadToEndAsync());
        var action = context.Request.Headers["SOAPACTION"].ToString().Trim('"').Split('#')[^1];
        var call = envelope.Descendants().First(e => e.Name.LocalName == action);
        Func<string, string?> Argument = name => call.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;
        if (Argument("InstanceID") != "0" || Argument("Channel") != "Master") return Results.StatusCode(500);

        string result;
        lock (gate)
        {
            switch (action)
            {
                case "GetVolume":
                    result = $"<CurrentVolume>{settings["volume"]}</CurrentVolume>";
                    break;
                case "GetMute":
                    result = $"<CurrentMute>{(Flag("muted") ? 1 : 0)}</CurrentMute>";
                    break;
                case "SetVolume" when int.TryParse(Argument("DesiredVolume"), out var volume) && volume is >= 0 and <= 100:
                    settings["volume"] = volume;
                    result = "";
                    break;
                case "SetMute" when Argument("DesiredMute") is "0" or "1":
                    settings["muted"] = Argument("DesiredMute") == "1";
                    result = "";
                    break;
                default:
                    return Results.StatusCode(500);
            }
        }
        return Results.Text(
            "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body>" +
            $"<u:{action}Response xmlns:u=\"{RenderingControl}\">{result}</u:{action}Response></s:Body></s:Envelope>", "text/xml");
    }

    private bool RendererAnswers(HttpContext context)
    {
        lock (gate)
        {
            if ((IsOn || Flag("upnp_in_standby")) && Flag("upnp")) return true;
        }
        context.Abort();
        return false;
    }

    private async Task ListenForWakeAsync()
    {
        try
        {
            while (true)
            {
                var packet = (await wake.ReceiveAsync(stop.Token)).Buffer;
                if (packet.Length != 102 || packet.Take(6).Any(b => b != 0xFF)) continue;
                lock (gate) wakePackets.Add(string.Join(':', packet.Skip(6).Take(6).Select(b => b.ToString("x2"))));
                Changed();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    private void CloseSockets()
    {
        List<WebSocket> open;
        lock (gate) open = [.. sockets];
        foreach (var socket in open) socket.Abort();
    }

    private Task SendAsync(WebSocket socket, JsonObject message) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, stop.Token);

    private async Task CloseAsync(WebSocket socket)
    {
        try
        {
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, stop.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
        }
    }
}
