using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Reeve.Plugins.Onvif.Simulator;

public sealed record ReceivedCall(string Operation, string Path, string? Authorization, string Body);

public sealed class OnvifSimulator : IAsyncDisposable
{
    private const string Picture = "GET snapshot";

    private readonly WebApplication _app;
    private readonly Lock _gate = new();
    private readonly CameraModel _camera;
    private readonly SignIn _signIn;
    private readonly Subscriptions _subscriptions = new();
    private int _refusedSignIns;
    private readonly List<ReceivedCall> _received = [];
    private readonly CancellationTokenSource _stopping = new();
    private TimeSpan _elapsed;
    private volatile bool _down;

    private OnvifSimulator(WebApplication app, CameraModel camera) =>
        (_app, _camera, _signIn) = (app, camera, new SignIn(camera));

    public event Action<ReceivedCall>? CallReceived;

    public Uri Address { get; private set; } = null!;

    public IReadOnlyList<ReceivedCall> Received
    {
        get { lock (_gate) { return [.. _received]; } }
    }

    public int RefusedSignIns => Volatile.Read(ref _refusedSignIns);

    public int LiveSubscriptions => _subscriptions.Live;

    public int CreatedSubscriptions => _subscriptions.Created;

    public static async Task<OnvifSimulator> StartAsync(CameraModel camera, int port = 0, string host = "127.0.0.1")
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://{host}:{port}");
        var app = builder.Build();
        var simulator = new OnvifSimulator(app, camera);
        app.MapPost("/{**path}", simulator.AnswerAsync);
        app.MapGet("/snapshot.jpg", simulator.AnswerPictureAsync);
        await app.StartAsync();
        simulator.Address = new Uri(app.Urls.First());
        return simulator;
    }

    public T Read<T>(Func<CameraModel, T> read)
    {
        lock (_gate)
        {
            return read(_camera);
        }
    }

    public void Change(Action<CameraModel> change)
    {
        lock (_gate)
        {
            change(_camera);
        }
    }

    public int Count(string operation) => Received.Count(call => call.Operation == operation);

    public void Report(string key, SimulatedState state, string operation = "Changed")
    {
        string message;
        lock (_gate)
        {
            _camera.States[key] = state;
            message = Replies.Notification(_camera, state, operation, Now);
        }

        _subscriptions.Publish(message);
    }

    public void Signal(SimulatedState state, string operation = "Changed")
    {
        string message;
        lock (_gate)
        {
            message = Replies.Notification(_camera, state, operation, Now);
        }

        _subscriptions.Publish(message);
    }

    public void RememberSilently(string key, SimulatedState state) => Change(camera => camera.States[key] = state);

    public void Pass(TimeSpan time)
    {
        lock (_gate)
        {
            _elapsed += time;
        }
    }

    public void Restart()
    {
        _subscriptions.Clear();
        _signIn.NewNonce();
    }

    public void GoDown() => (_down, _) = (true, Clear());

    public void ComeBack() => _down = false;

    private bool Clear()
    {
        Restart();
        return true;
    }

    private DateTimeOffset Now => DateTimeOffset.UtcNow + _camera.ClockOffset;

    private DateTimeOffset SubscriptionClock => DateTimeOffset.UtcNow + _elapsed;

    private async Task AnswerPictureAsync(HttpContext http)
    {
        Note(new ReceivedCall(Picture, http.Request.Path, http.Request.Headers.Authorization, ""));
        if (_down)
        {
            http.Abort();
            return;
        }

        if (Read(c => c.SnapshotNeedsSignIn))
        {
            http.Response.StatusCode = 401;
            http.Response.Headers.WWWAuthenticate = _signIn.Challenge;
            return;
        }

        http.Response.ContentType = "image/jpeg";
        await http.Response.Body.WriteAsync(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
    }

    private void Note(ReceivedCall call)
    {
        lock (_gate)
        {
            _received.Add(call);
        }

        CallReceived?.Invoke(call);
    }

    private async Task AnswerAsync(HttpContext http)
    {
        var text = await new StreamReader(http.Request.Body).ReadToEndAsync();
        var envelope = XElement.Parse(text);
        var operation = envelope.Elements().Single(e => e.Name.LocalName == "Body").Elements().First();
        var name = operation.Name.LocalName;
        Note(new ReceivedCall(name, http.Request.Path, http.Request.Headers.Authorization, text));
        if (_down)
        {
            http.Abort();
            return;
        }

        if (Read(c => c.Misbehaviours.TryGetValue(name, out var how) ? how : (Misbehaviour?)null) is { } misbehaviour
            && await MisbehaveAsync(http, misbehaviour))
        {
            return;
        }

        if (!Admits(http, envelope, name))
        {
            if (Read(c => c.SignIn) == SignInMode.MessageDigest || http.Request.Headers.Authorization.Count > 0)
            {
                Interlocked.Increment(ref _refusedSignIns);
            }

            await RefuseAccessAsync(http);
            return;
        }

        var (status, body) = await RunAsync(http, envelope, operation);
        await WriteAsync(http, status, body);
    }

    private bool Admits(HttpContext http, XElement envelope, string name)
    {
        if (_camera.Username is null || name is "GetSystemDateAndTime")
        {
            return true;
        }

        return Read(c => c.SignIn) switch
        {
            SignInMode.MessageDigest => _signIn.AcceptsMessage(envelope, Now),
            SignInMode.HttpDigest => _signIn.AcceptsHeader(http.Request.Headers.Authorization, "POST", http.Request.Path + http.Request.QueryString),
            _ => false,
        };
    }

    private async Task RefuseAccessAsync(HttpContext http)
    {
        if (Read(c => c.SignIn) != SignInMode.MessageDigest)
        {
            http.Response.StatusCode = 401;
            http.Response.Headers.WWWAuthenticate = _signIn.Challenge;
            return;
        }

        await WriteAsync(http, 400, Replies.Fault(Prefix, "ter:NotAuthorized", "Sender not Authorized"));
    }

    private string Prefix => Read(c => c.EnvelopePrefix);

    private static async Task WriteAsync(HttpContext http, int status, string body)
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = "application/soap+xml; charset=utf-8";
        await http.Response.WriteAsync(body);
    }

    private async Task<bool> MisbehaveAsync(HttpContext http, Misbehaviour how)
    {
        switch (how)
        {
            case Misbehaviour.Refuse:
                await WriteAsync(http, 500, Replies.Fault(Prefix, "ter:ActionNotSupported", "Optional Action Not Implemented"));
                return true;
            case Misbehaviour.RefuseAccess:
                await WriteAsync(http, 400, Replies.Fault(Prefix, "ter:NotAuthorized", "Sender not Authorized"));
                return true;
            case Misbehaviour.Garbage:
                await WriteAsync(http, 200, Replies.Envelope(Prefix, "<tds:Broken><unclosed></tds:Broken>"));
                return true;
            case Misbehaviour.DocumentType:
                await WriteAsync(http, 200, """
                    <!DOCTYPE e [<!ENTITY f SYSTEM "file:///etc/hostname"><!ENTITY a "aaaaaaaaaa"><!ENTITY b "&a;&a;&a;&a;&a;&a;&a;&a;">]>
                    <s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope"><s:Body><x>&f;&b;</x></s:Body></s:Envelope>
                    """);
                return true;
            case Misbehaviour.Endless:
                await WriteAsync(http, 200, Replies.Envelope(Prefix, $"<x>{new string('x', 3 * 1024 * 1024)}</x>"));
                return true;
            case Misbehaviour.Bottomless:
                await WriteAsync(http, 200, Replies.Envelope(Prefix,
                    string.Concat(Enumerable.Repeat("<a>", 250_000)) + string.Concat(Enumerable.Repeat("</a>", 250_000))));
                return true;
            case Misbehaviour.NoAnswer:
                await Task.Delay(Timeout.Infinite, CancellationTokenSource
                    .CreateLinkedTokenSource(http.RequestAborted, _stopping.Token).Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                http.Abort();
                return true;
            case Misbehaviour.HangUp:
                http.Abort();
                return true;
            case Misbehaviour.BareRefusal:
                http.Response.StatusCode = 400;
                await http.Response.WriteAsync("unsupported operation");
                return true;
            case Misbehaviour.ServerError:
                http.Response.StatusCode = 503;
                await http.Response.WriteAsync("<html>busy</html>");
                return true;
            default:
                return false;
        }
    }

    private async Task<(int Status, string Body)> RunAsync(HttpContext http, XElement envelope, XElement operation)
    {
        var name = operation.Name.LocalName;
        if (Read(c => c.HasEvents) && await RunEventsAsync(http, envelope, operation) is { } events)
        {
            return events;
        }

        lock (_gate)
        {
            var reply = Device(operation, name) ?? Media(operation, name) ?? (_camera.HasPtz ? Ptz(operation, name) : null);
            return reply is null
                ? (500, Replies.Fault(_camera.EnvelopePrefix, "ter:ActionNotSupported", "Optional Action Not Implemented"))
                : (200, Replies.Envelope(_camera.EnvelopePrefix, reply));
        }
    }

    private string Root(string? authority) => $"http://{authority ?? Address.Authority}";

    private static string Field(XElement operation, string name) =>
        operation.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value ?? "";

    private string? Device(XElement operation, string name)
    {
        switch (name)
        {
            case "GetSystemDateAndTime": return Replies.Clock(Now);
            case "GetServices" when _camera.ListsServices: return Replies.Services(_camera, Root(_camera.AdvertisedAuthority));
            case "GetCapabilities": return Replies.Capabilities(_camera, Root(_camera.AdvertisedAuthority));
            case "GetDeviceInformation": return Replies.Information(_camera);
            case "GetNetworkInterfaces": return Replies.NetworkInterfaces();
            case "GetRelayOutputs": return Replies.Relays(_camera);
            case "SetRelayOutputState" when _camera.Relays.Exists(r => r.Token == Field(operation, "RelayOutputToken")):
                _camera.RelayStates[Field(operation, "RelayOutputToken")] = Field(operation, "LogicalState") == "active";
                return "<tds:SetRelayOutputStateResponse/>";
            case "SystemReboot":
                _camera.Restarts++;
                return "<tds:SystemRebootResponse><tds:Message>Rebooting</tds:Message></tds:SystemRebootResponse>";
            default: return null;
        }
    }

    private string? Media(XElement operation, string name)
    {
        var modern = operation.Name.NamespaceName == "http://www.onvif.org/ver20/media/wsdl";
        if (modern ? !_camera.HasMedia2 : !_camera.HasMedia || operation.Name.NamespaceName != "http://www.onvif.org/ver10/media/wsdl")
        {
            return null;
        }

        var token = Field(operation, "ProfileToken");
        switch (name)
        {
            case "GetProfiles": return modern ? Replies.Media2Profiles(_camera) : Replies.MediaProfiles(_camera);
            case "GetServiceCapabilities" when !modern:
                return "<trt:GetServiceCapabilitiesResponse><trt:Capabilities SnapshotUri=\"true\"><trt:ProfileCapabilities/><trt:StreamingCapabilities/></trt:Capabilities></trt:GetServiceCapabilitiesResponse>";
            case "GetStreamUri" when _camera.Profiles.Exists(p => p.Token == token):
                var stream = $"rtsp://{_camera.StreamUserInfo}{_camera.StreamAuthority ?? $"{Address.Host}:8554"}/live/{token}?tcp=1&channel=1";
                return modern ? Replies.Media2Uri(name, stream) : Replies.MediaUri(name, stream);
            case "GetSnapshotUri" when _camera.Profiles.Exists(p => p.Token == token):
                var still = $"{Root(_camera.AdvertisedAuthority)}/snapshot.jpg?profile={token}";
                return modern ? Replies.Media2Uri(name, still) : Replies.MediaUri(name, still);
            default: return null;
        }
    }

    private string? Ptz(XElement operation, string name)
    {
        switch (name)
        {
            case "GetNode" or "GetNodes": return Replies.Node(_camera, name);
            case "GetPresets": return Replies.Presets(_camera);
            case "GetServiceCapabilities": return "<tptz:GetServiceCapabilitiesResponse><tptz:Capabilities/></tptz:GetServiceCapabilitiesResponse>";
            case "GetStatus":
                var moving = _camera.PollsWhileMoving > 0;
                _camera.PollsWhileMoving = Math.Max(0, _camera.PollsWhileMoving - 1);
                return Replies.Status(_camera, moving, Now);
            case "AbsoluteMove" when _camera.HasAbsolutePosition:
                foreach (var part in operation.Descendants())
                {
                    if (part.Name.LocalName == "PanTilt")
                    {
                        (_camera.Pan, _camera.Tilt) = (Number(part, "x"), Number(part, "y"));
                    }
                    else if (part.Name.LocalName == "Zoom")
                    {
                        _camera.Zoom = Number(part, "x");
                    }
                }

                return "<tptz:AbsoluteMoveResponse/>";
            case "GotoPreset" when _camera.Presets.Exists(p => p.Token == Field(operation, "PresetToken")):
                return "<tptz:GotoPresetResponse/>";
            default: return null;
        }
    }

    private static double Number(XElement part, string name) => double.Parse(part.Attribute(name)!.Value, CultureInfo.InvariantCulture);

    private async Task<(int Status, string Body)?> RunEventsAsync(HttpContext http, XElement envelope, XElement operation)
    {
        (int, string) Ok(string body, string action = "") => (200, Replies.Envelope(Prefix, body, action));
        switch (operation.Name.LocalName)
        {
            case "GetEventProperties" when Read(c => c.ListsTopics): return Ok(Read(Replies.Topics));
            case "GetServiceCapabilities" when operation.Name.NamespaceName.Contains("events", StringComparison.Ordinal):
                return Ok("<tev:GetServiceCapabilitiesResponse><tev:Capabilities WSPullPointSupport=\"true\" MaxPullPoints=\"4\"/></tev:GetServiceCapabilitiesResponse>");
            case "CreatePullPointSubscription" when LiveSubscriptions >= Read(c => c.MostSubscriptions):
                return (500, Replies.Fault(Prefix, "ter:Action", "Too many subscriptions"));
            case "CreatePullPointSubscription": return Ok(Subscribe(Field(operation, "InitialTerminationTime")));
            case "PullMessages" or "SetSynchronizationPoint" or "Renew" or "Unsubscribe": break;
            default: return null;
        }

        var id = Read(c => c.UsesReferenceParameters)
            ? envelope.Descendants().FirstOrDefault(e => e.Name.LocalName == "SubscriptionId")?.Value ?? ""
            : http.Request.Path.Value!.Split('/')[^1];
        if (_subscriptions.Find(id, SubscriptionClock) is not { } subscription)
        {
            return (500, Replies.Fault(Prefix, "ter:InvalidArgVal", "Subscription does not exist"));
        }

        return operation.Name.LocalName switch
        {
            "PullMessages" => await PullAsync(http, subscription, operation),
            "SetSynchronizationPoint" => Ok(Synchronize(subscription)),
            "Renew" => Ok(Renew(subscription, Field(operation, "TerminationTime"))),
            _ => Ok(Unsubscribe(subscription)),
        };
    }

    private TimeSpan Granted(string wanted)
    {
        var asked = wanted.Length > 0 ? XmlConvert.ToTimeSpan(wanted) : TimeSpan.FromMinutes(1);
        var most = Read(c => c.LongestSubscription);
        return asked < most ? asked : most;
    }

    private string Times(string prefix, Subscription subscription) =>
        $"<{prefix}:CurrentTime>{Replies.Time(SubscriptionClock)}</{prefix}:CurrentTime><{prefix}:TerminationTime>{Replies.Time(subscription.Expires)}</{prefix}:TerminationTime>";

    private string Subscribe(string wanted)
    {
        var subscription = _subscriptions.Create(SubscriptionClock + Granted(wanted));
        var root = Root(Read(c => c.SubscriptionAuthority ?? c.AdvertisedAuthority));
        var reference = Read(c => c.UsesReferenceParameters)
            ? $"<wsa5:Address>{root}/onvif/services</wsa5:Address><wsa5:ReferenceParameters><acme:SubscriptionId>{subscription.Id}</acme:SubscriptionId></wsa5:ReferenceParameters>"
            : $"<wsa5:Address>{root}/onvif/subscription/{subscription.Id}</wsa5:Address>";
        if (Read(c => c.RepeatsStates))
        {
            Repeat(subscription);
        }

        return $"<tev:CreatePullPointSubscriptionResponse><tev:SubscriptionReference>{reference}</tev:SubscriptionReference>"
             + $"{Times("wsnt", subscription)}</tev:CreatePullPointSubscriptionResponse>";
    }

    private void Repeat(Subscription subscription)
    {
        lock (_gate)
        {
            foreach (var state in _camera.States.Values)
            {
                subscription.Add(Replies.Notification(_camera, state, _camera.RepeatOperation, Now));
            }
        }
    }

    private string Synchronize(Subscription subscription)
    {
        if (Read(c => c.RepeatsStates))
        {
            Repeat(subscription);
        }

        return "<tev:SetSynchronizationPointResponse/>";
    }

    private string Renew(Subscription subscription, string wanted)
    {
        subscription.Expires = SubscriptionClock + Granted(wanted);
        return $"<wsnt:RenewResponse><wsnt:TerminationTime>{Replies.Time(subscription.Expires)}</wsnt:TerminationTime><wsnt:CurrentTime>{Replies.Time(SubscriptionClock)}</wsnt:CurrentTime></wsnt:RenewResponse>";
    }

    private string Unsubscribe(Subscription subscription)
    {
        _subscriptions.Remove(subscription);
        return "<wsnt:UnsubscribeResponse/>";
    }

    private async Task<(int, string)> PullAsync(HttpContext http, Subscription subscription, XElement operation)
    {
        var patience = Read(c => c.AnswersPullsAtOnce) ? TimeSpan.Zero : XmlConvert.ToTimeSpan(Field(operation, "Timeout"));
        using var over = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, _stopping.Token);
        var messages = await subscription.TakeAsync(int.Parse(Field(operation, "MessageLimit"), CultureInfo.InvariantCulture), patience, over.Token);
        if (subscription.Ended)
        {
            http.Abort();
            return (500, "");
        }

        if (Read(c => c.ExtendsOnPull))
        {
            subscription.Expires = SubscriptionClock + Granted("PT2M");
        }

        var body = new StringBuilder("<tev:PullMessagesResponse>").Append(Times("tev", subscription));
        messages.ToList().ForEach(message => body.Append(message));
        return (200, Replies.Envelope(Prefix, body.Append("</tev:PullMessagesResponse>").ToString(),
            "http://www.onvif.org/ver10/events/wsdl/PullPointSubscription/PullMessagesResponse"));
    }

    public Task UntilStoppedAsync() => _app.WaitForShutdownAsync();

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _subscriptions.Clear();
        await _app.DisposeAsync();
        _stopping.Dispose();
    }
}
