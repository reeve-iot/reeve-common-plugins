using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Reeve.Plugins.Shared.Onvif;

internal sealed record OnvifAddress(string Action, string To, IReadOnlyList<XElement> ReferenceParameters);

internal sealed record OnvifCall(Uri Service, XElement Operation)
{
    public bool Authenticate { get; init; } = true;

    public OnvifAddress? Address { get; init; }

    public TimeSpan? Timeout { get; init; }

    public string Name => Operation.Name.LocalName;
}

internal sealed class OnvifSoapClient
{
    private const int LongestReason = 200;

    private static readonly TimeSpan LargestClockOffset = TimeSpan.FromDays(54_750);

    private static readonly string[] AccessFaults = ["NotAuthorized", "FailedAuthentication", "FailedCheck"];

    private readonly HttpClient _http;
    private readonly OnvifEndpoint _endpoint;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly bool _answersHttpDigest;

    private readonly Lock _digestGate = new();

    private long _clockOffsetTicks;
    private volatile HttpDigest? _digest;

    public OnvifSoapClient(HttpClient http, OnvifEndpoint endpoint, Func<DateTimeOffset> utcNow, bool answersHttpDigest = false)
    {
        (_http, _endpoint, _utcNow, _answersHttpDigest) = (http, endpoint, utcNow, answersHttpDigest);
        if (http.MaxResponseContentBufferSize > OnvifXml.MaxDocumentCharacters)
        {
            http.MaxResponseContentBufferSize = OnvifXml.MaxDocumentCharacters;
        }
    }

    public TimeSpan ClockOffset => TimeSpan.FromTicks(Interlocked.Read(ref _clockOffsetTicks));

    public async Task ReadClockAsync(TimeSpan? timeout, CancellationToken cancellationToken) =>
        Interlocked.Exchange(ref _clockOffsetTicks,
            (await ReadClockOffsetAsync(timeout, cancellationToken).ConfigureAwait(false)).Ticks);

    public async Task<XElement> CallAsync(OnvifCall call, CancellationToken cancellationToken)
    {
        var used = call.Authenticate ? _digest : null;
        var answer = await SendAsync(call, used, cancellationToken).ConfigureAwait(false);
        if (answer.Status == HttpStatusCode.Unauthorized && call.Authenticate && _answersHttpDigest
            && _endpoint.Username is not null && answer.Challenge is { } challenge && challenge.IsNewAfter(used))
        {
            used = Share(challenge, used);
            answer = await SendAsync(call, used, cancellationToken).ConfigureAwait(false);
        }

        if (used?.SurvivesAnswer(answer.Status == HttpStatusCode.Unauthorized) is false)
        {
            Drop(used);
        }

        return Read(call, answer);
    }

    private HttpDigest Share(HttpDigest challenge, HttpDigest? refused)
    {
        lock (_digestGate)
        {
            if (_digest is not { } current || ReferenceEquals(current, refused) || !challenge.IsSameAs(current))
            {
                _digest = current = challenge;
            }

            return current;
        }
    }

    private void Drop(HttpDigest refused)
    {
        lock (_digestGate)
        {
            if (ReferenceEquals(_digest, refused))
            {
                _digest = null;
            }
        }
    }

    private XElement Read(OnvifCall call, Answer answer)
    {
        var reply = OnvifXml.Parse(answer.Body).Child("Body")?.Elements().FirstOrDefault();
        if (reply?.Name.LocalName == "Fault")
        {
            var message = $"the camera at {_endpoint} refused {call.Name}: {Describe(reply)}";
            throw answer.Status == HttpStatusCode.Unauthorized || IsAccessFault(reply)
                ? new OnvifAccessException(message)
                : new OnvifRefusedException(message);
        }

        if (reply is not null && (int)answer.Status < 300)
        {
            return reply;
        }

        var unusable = $"the camera at {_endpoint} answered {call.Name} with HTTP {(int)answer.Status} and no SOAP reply";
        throw answer.Status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new OnvifAccessException(unusable),
            HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed
                or HttpStatusCode.InternalServerError or HttpStatusCode.NotImplemented => new OnvifRefusedException(unusable),
            _ => new OnvifException(unusable),
        };
    }

    private async Task<Answer> SendAsync(OnvifCall call, HttpDigest? digest, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, call.Service) { Content = Envelope(call) };
        if (digest is not null && call.Authenticate && _endpoint.Username is { } username)
        {
            request.Headers.Authorization = digest.Answer(HttpMethod.Post, call.Service, username, _endpoint.Password ?? "");
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (call.Timeout is { } timeout)
        {
            limit.CancelAfter(timeout);
        }

        try
        {
            using var response = await _http.SendAsync(request, limit.Token).ConfigureAwait(false);
            if (response.RequestMessage?.RequestUri is { } answered && answered.Host != call.Service.Host)
            {
                throw new OnvifException($"the camera at {_endpoint} redirected {call.Name} to another host");
            }

            return new Answer(response.StatusCode, await ReadTextAsync(response, limit.Token).ConfigureAwait(false),
                response.StatusCode == HttpStatusCode.Unauthorized ? HttpDigest.From(response.Headers.WwwAuthenticate) : null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            throw new OnvifUnansweredException($"the camera at {_endpoint} did not answer ({ex.Message})", MayHaveRun(ex), ex);
        }
    }

    private static bool MayHaveRun(Exception ex) =>
        ex is not HttpRequestException
        {
            HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError,
        };

    private static async Task<string> ReadTextAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
        }
    }

    private StringContent Envelope(OnvifCall call)
    {
        var envelope = new XElement(OnvifNames.Soap + "Envelope",
            new XAttribute(XNamespace.Xmlns + "s", OnvifNames.Soap),
            Header(call),
            new XElement(OnvifNames.Soap + "Body", call.Operation));
        var content = new StringContent(envelope.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "application/soap+xml");
        if (call.Address is { } address)
        {
            content.Headers.ContentType!.Parameters.Add(new NameValueHeaderValue("action", $"\"{address.Action}\""));
        }

        return content;
    }

    private XElement? Header(OnvifCall call)
    {
        var token = call.Authenticate ? Token() : null;
        if (token is null && call.Address is null)
        {
            return null;
        }

        return new XElement(OnvifNames.Soap + "Header", token, call.Address is { } address ? Addressed(address) : null);
    }

    private static object[] Addressed(OnvifAddress address) =>
    [
        new XElement(OnvifNames.Addressing + "Action", address.Action),
        new XElement(OnvifNames.Addressing + "MessageID", $"urn:uuid:{Guid.NewGuid()}"),
        new XElement(OnvifNames.Addressing + "To", address.To),
        .. address.ReferenceParameters.Select(parameter => new XElement(parameter)),
    ];

    private XElement? Token()
    {
        if (_endpoint.Username is null)
        {
            return null;
        }

        var nonce = RandomNumberGenerator.GetBytes(16);
        var created = (_utcNow() + ClockOffset).UtcDateTime
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var digest = SHA1.HashData([.. nonce, .. Encoding.UTF8.GetBytes(created),
            .. Encoding.UTF8.GetBytes(_endpoint.Password ?? "")]);

        return new XElement(OnvifNames.Security + "Security",
            new XAttribute(XNamespace.Xmlns + "wsse", OnvifNames.Security),
            new XAttribute(XNamespace.Xmlns + "wsu", OnvifNames.SecurityUtility),
            new XElement(OnvifNames.Security + "UsernameToken",
                new XElement(OnvifNames.Security + "Username", _endpoint.Username),
                new XElement(OnvifNames.Security + "Password", new XAttribute("Type", OnvifNames.PasswordDigestType),
                    Convert.ToBase64String(digest)),
                new XElement(OnvifNames.Security + "Nonce", new XAttribute("EncodingType", OnvifNames.Base64EncodingType),
                    Convert.ToBase64String(nonce)),
                new XElement(OnvifNames.SecurityUtility + "Created", created)));
    }

    private async Task<TimeSpan> ReadClockOffsetAsync(TimeSpan? timeout, CancellationToken cancellationToken)
    {
        try
        {
            var call = new OnvifCall(_endpoint.DeviceService, new XElement(OnvifNames.Device + "GetSystemDateAndTime"))
            {
                Authenticate = false,
                Timeout = timeout,
            };
            var utc = (await CallAsync(call, cancellationToken).ConfigureAwait(false))
                .Descendants().FirstOrDefault(e => e.Name.LocalName == "UTCDateTime");
            if (utc is null)
            {
                return TimeSpan.Zero;
            }

            int Part(string group, string name) => (int?)utc.Child(group).Child(name) ?? -1;
            var cameraNow = new DateTimeOffset(
                Part("Date", "Year"), Part("Date", "Month"), Part("Date", "Day"),
                Part("Time", "Hour"), Part("Time", "Minute"), Part("Time", "Second"), TimeSpan.Zero);
            var offset = cameraNow - _utcNow();
            return offset.Duration() <= LargestClockOffset ? offset : TimeSpan.Zero;
        }
        catch (Exception ex) when (ex is OnvifException or ArgumentOutOfRangeException or FormatException or OverflowException)
        {
            return TimeSpan.Zero;
        }
    }

    private static bool IsAccessFault(XElement fault) =>
        Codes(fault).Any(code => AccessFaults.Contains(code[(code.IndexOf(':') + 1)..], StringComparer.OrdinalIgnoreCase));

    private static IEnumerable<string> Codes(XElement fault) =>
        fault.Descendants().Where(e => e.Name.LocalName is "Value" or "faultcode").Select(e => e.Value.Trim())
            .Where(value => value.Length > 0);

    private static string Describe(XElement fault)
    {
        var reason = fault.Child("Reason").Text("Text") ?? fault.Text("faultstring");
        return OnvifText.Printable((reason, Codes(fault).LastOrDefault()) switch
        {
            ({ } said, { } code) => $"{said} ({code})",
            ({ } said, null) => said,
            (null, { } code) => code,
            _ => "no reason given",
        }, LongestReason);
    }

    private sealed record Answer(HttpStatusCode Status, string Body, HttpDigest? Challenge);
}
