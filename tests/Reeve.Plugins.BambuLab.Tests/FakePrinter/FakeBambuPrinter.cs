using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.BambuLab.Tests.FakePrinter;

internal sealed class FakeBambuPrinter : IAsyncDisposable
{
    private readonly TcpListener listener;
    private readonly X509Certificate2 certificate;
    private readonly CancellationTokenSource stop = new();
    private readonly Lock gate = new();
    private readonly List<Session> sessions = [];
    private readonly List<JsonObject> requests = [];
    private readonly Task acceptLoop;
    private int handshakes;
    private int connectionsEnded;
    private int logins;
    private int unansweredLogins;
    private int unansweredSubscriptions;
    private int sequence;

    public FakeBambuPrinter(string serial, string accessCode, JsonObject print, JsonArray modules)
    {
        Serial = serial;
        AccessCode = accessCode;
        Print = print;
        Modules = modules;
        ReportSerial(serial);
        certificate = CreateCertificate(serial);
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        acceptLoop = Task.Run(AcceptAsync);
    }

    public string Serial { get; }

    public string AccessCode { get; set; }

    public JsonObject Print { get; }

    public JsonArray Modules { get; }

    public bool AnswersVersion { get; set; } = true;

    public bool AnswersPushAll { get; set; } = true;

    public bool AcceptsLogins { get; set; } = true;

    public bool AnswersLogins { get; set; } = true;

    public bool AnswersSubscriptions { get; set; } = true;

    public bool AnswersCommands { get; set; } = true;

    public bool DropsOnCommand { get; set; }

    public string? CommandRefusal { get; set; }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    public string Fingerprint => certificate.GetCertHashString(HashAlgorithmName.SHA256);

    public int Handshakes => Volatile.Read(ref handshakes);

    public int ConnectionsEnded => Volatile.Read(ref connectionsEnded);

    public int Logins => Volatile.Read(ref logins);

    public int UnansweredLogins => Volatile.Read(ref unansweredLogins);

    public int UnansweredSubscriptions => Volatile.Read(ref unansweredSubscriptions);

    public int Subscribers
    {
        get
        {
            lock (gate)
            {
                return sessions.Count(s => s.Subscribed);
            }
        }
    }

    public IReadOnlyList<JsonObject> Requests
    {
        get
        {
            lock (gate)
            {
                return requests.ToArray();
            }
        }
    }

    public IReadOnlyList<JsonObject> RequestsNamed(string section, string command) =>
        Requests.Where(r => r[section] is JsonObject body && (string?)body["command"] == command).ToList();

    public async Task ReportAsync(JsonObject changes)
    {
        JsonObject message;
        lock (gate)
        {
            Overlay(Print, changes);
            var body = (JsonObject)changes.DeepClone();
            body["command"] = "push_status";
            body["msg"] = 1;
            body["sequence_id"] = NextSequence();
            message = new JsonObject { ["print"] = body };
        }

        await BroadcastAsync(message);
    }

    public void ReportSerial(string? serial)
    {
        foreach (var module in Modules.OfType<JsonObject>().Where(m => (string?)m["name"] == "ota"))
        {
            module["sn"] = serial;
        }
    }

    public async Task ReportInFullAsync()
    {
        JsonObject message;
        lock (gate)
        {
            message = FullReport();
        }

        await BroadcastAsync(message);
    }

    public void DropConnections()
    {
        Session[] open;
        lock (gate)
        {
            open = sessions.ToArray();
        }

        foreach (var session in open)
        {
            session.Close();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        listener.Stop();
        DropConnections();
        await acceptLoop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        certificate.Dispose();
        stop.Dispose();
    }

    private static X509Certificate2 CreateCertificate(string serial)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={serial}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var selfSigned = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(selfSigned.Export(X509ContentType.Pfx), password: null);
    }

    private static void Overlay(JsonObject target, JsonObject changes)
    {
        foreach (var (name, value) in changes)
        {
            if (value is JsonObject nested && target[name] is JsonObject existing)
            {
                Overlay(existing, nested);
            }
            else
            {
                target[name] = value?.DeepClone();
            }
        }
    }

    private string NextSequence() => Interlocked.Increment(ref sequence).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private async Task AcceptAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        var session = new Session(client);
        try
        {
            var tls = new SslStream(client.GetStream());
            session.Stream = tls;
            await tls.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions { ServerCertificate = certificate, EnabledSslProtocols = SslProtocols.Tls12 },
                stop.Token);
            Interlocked.Increment(ref handshakes);

            lock (gate)
            {
                sessions.Add(session);
            }

            while (await MqttWire.ReadPacketAsync(tls, stop.Token) is { } packet)
            {
                if (!await HandleAsync(session, packet))
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException
                                       or AuthenticationException or InvalidDataException)
        {
        }
        finally
        {
            lock (gate)
            {
                sessions.Remove(session);
            }

            session.Close();
            Interlocked.Increment(ref connectionsEnded);
        }
    }

    private async Task<bool> HandleAsync(Session session, MqttPacket packet)
    {
        switch (packet.Type)
        {
            case MqttWire.ConnectType when !AcceptsLogins:
                return false;

            case MqttWire.ConnectType when !AnswersLogins:
                Interlocked.Increment(ref unansweredLogins);
                return true;

            case MqttWire.ConnectType:
                var login = MqttWire.ParseConnect(packet.Body);
                var accepted = login.Username == "bblp" && login.Password == AccessCode;
                await session.SendAsync(MqttWire.ConnAck(accepted ? (byte)0 : (byte)4), stop.Token);
                if (accepted)
                {
                    Interlocked.Increment(ref logins);
                    session.LoggedIn = true;
                }

                return accepted;

            case MqttWire.SubscribeType when !AnswersSubscriptions:
                Interlocked.Increment(ref unansweredSubscriptions);
                return true;

            case MqttWire.SubscribeType when session.LoggedIn:
                var (subscribeId, topic) = MqttWire.ParseSubscribe(packet.Body);
                var granted = topic == $"device/{Serial}/report";
                await session.SendAsync(MqttWire.SubAck(subscribeId, granted ? (byte)0 : (byte)0x80), stop.Token);
                session.Subscribed = granted;
                return true;

            case MqttWire.PublishType when session.LoggedIn:
                var (publishTopic, payload) = MqttWire.ParsePublish(packet.Flags, packet.Body);
                if (publishTopic == $"device/{Serial}/request" && JsonNode.Parse(payload) is JsonObject request)
                {
                    await AnswerAsync(request);
                }

                return true;

            case MqttWire.PingRequestType:
                await session.SendAsync(MqttWire.PingResponse(), stop.Token);
                return true;

            default:
                return false;
        }
    }

    private async Task AnswerAsync(JsonObject request)
    {
        JsonObject? commandAnswer;
        JsonObject? answer;
        lock (gate)
        {
            requests.Add((JsonObject)request.DeepClone());
            commandAnswer = AnswerCommand(request);
            answer = commandAnswer is not null && CommandRefusal is not null ? null : Answer(request);
        }

        if (commandAnswer is not null && DropsOnCommand)
        {
            DropConnections();
            return;
        }

        if (commandAnswer is not null && AnswersCommands)
        {
            await BroadcastAsync(commandAnswer);
        }

        if (answer is not null)
        {
            await BroadcastAsync(answer);
        }
    }

    private JsonObject? AnswerCommand(JsonObject request)
    {
        var section = request["print"] is not null ? "print" : request["system"] is not null ? "system" : null;
        if (section is null)
        {
            return null;
        }

        var body = (JsonObject)request[section]!.DeepClone();
        body["result"] = CommandRefusal is null ? "success" : "failed";
        body["reason"] = CommandRefusal ?? "success";
        return new JsonObject { [section] = body };
    }

    private JsonObject? Answer(JsonObject request)
    {
        if (request["pushing"] is JsonObject pushing && (string?)pushing["command"] == "pushall")
        {
            return AnswersPushAll ? FullReport() : null;
        }

        if (request["info"] is JsonObject info && (string?)info["command"] == "get_version")
        {
            return AnswersVersion
                ? new JsonObject
                {
                    ["info"] = new JsonObject
                    {
                        ["command"] = "get_version",
                        ["sequence_id"] = NextSequence(),
                        ["module"] = Modules.DeepClone(),
                    },
                }
                : null;
        }

        if (request["system"] is JsonObject system && (string?)system["command"] == "ledctrl")
        {
            foreach (var light in ((JsonArray)Print["lights_report"]!).OfType<JsonObject>())
            {
                if ((string?)light["node"] == (string?)system["led_node"])
                {
                    light["mode"] = (string?)system["led_mode"];
                }
            }

            return Status(new JsonObject { ["lights_report"] = Print["lights_report"]!.DeepClone() });
        }

        return request["print"] is JsonObject print ? AnswerPrint(print) : null;
    }

    private JsonObject FullReport()
    {
        var full = (JsonObject)Print.DeepClone();
        full["command"] = "push_status";
        full["msg"] = 0;
        full["sequence_id"] = NextSequence();
        return new JsonObject { ["print"] = full };
    }

    private JsonObject? AnswerPrint(JsonObject print)
    {
        var changes = new JsonObject();
        switch ((string?)print["command"])
        {
            case "pause":
                changes["gcode_state"] = "PAUSE";
                break;
            case "resume":
                changes["gcode_state"] = "RUNNING";
                break;
            case "stop":
                changes["gcode_state"] = "FAILED";
                break;
            case "print_speed":
                changes["spd_lvl"] = int.Parse((string)print["param"]!, System.Globalization.CultureInfo.InvariantCulture);
                break;
            case "gcode_line":
                ApplyGcode((string)print["param"]!, changes);
                break;
            default:
                return null;
        }

        Overlay(Print, changes);
        return Status(changes);
    }

    private static void ApplyGcode(string gcode, JsonObject changes)
    {
        foreach (var line in gcode.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var value = int.Parse(words[^1].AsSpan(1), System.Globalization.CultureInfo.InvariantCulture);
            switch (words[0])
            {
                case "M104":
                    changes["nozzle_target_temper"] = value;
                    break;
                case "M140":
                    changes["bed_target_temper"] = value;
                    break;
                case "M106":
                    var field = words[1] switch
                    {
                        "P1" => "cooling_fan_speed",
                        "P2" => "big_fan1_speed",
                        _ => "big_fan2_speed",
                    };
                    changes[field] = ((int)Math.Round(value / 255.0 * 15)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    break;
            }
        }
    }

    private JsonObject Status(JsonObject changes)
    {
        changes["command"] = "push_status";
        changes["msg"] = 1;
        changes["sequence_id"] = NextSequence();
        return new JsonObject { ["print"] = changes };
    }

    private async Task BroadcastAsync(JsonObject message)
    {
        Session[] targets;
        lock (gate)
        {
            targets = sessions.Where(s => s.Subscribed).ToArray();
        }

        var packet = MqttWire.Publish($"device/{Serial}/report", Encoding.UTF8.GetBytes(message.ToJsonString()));
        foreach (var session in targets)
        {
            try
            {
                await session.SendAsync(packet, stop.Token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
            }
        }
    }

    private sealed class Session(TcpClient client)
    {
        private readonly SemaphoreSlim writing = new(1, 1);

        public SslStream? Stream { get; set; }

        public bool LoggedIn { get; set; }

        public volatile bool Subscribed;

        public async Task SendAsync(byte[] packet, CancellationToken ct)
        {
            await writing.WaitAsync(ct);
            try
            {
                await Stream!.WriteAsync(packet, ct);
                await Stream.FlushAsync(ct);
            }
            finally
            {
                writing.Release();
            }
        }

        public void Close()
        {
            Subscribed = false;
            client.Close();
        }
    }
}
