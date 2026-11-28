using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Reeve.Plugins.RtspCamera.Onvif;

public sealed class OnvifException(string message, Exception? inner = null) : Exception(message, inner);

public sealed record PtzRange(double MinX, double MaxX, double MinY, double MaxY);

public sealed record PtzStatus(double? X, double? Y, bool? Moving);

public sealed class OnvifPtzClient
{
    private static readonly XNamespace Soap = "http://www.w3.org/2003/05/soap-envelope";
    private static readonly XNamespace Tds = "http://www.onvif.org/ver10/device/wsdl";
    private static readonly XNamespace Trt = "http://www.onvif.org/ver10/media/wsdl";
    private static readonly XNamespace Tptz = "http://www.onvif.org/ver20/ptz/wsdl";
    private static readonly XNamespace Tt = "http://www.onvif.org/ver10/schema";
    private static readonly XNamespace Wsse =
        "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";
    private static readonly XNamespace Wsu =
        "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd";

    private const string PasswordDigestType =
        "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-username-token-profile-1.0#PasswordDigest";
    private const string Base64EncodingType =
        "http://docs.oasis-open.org/wss/2004/01/oasis-200401-soap-message-security-1.0#Base64Binary";

    public const string PositionGenericSpace = "http://www.onvif.org/ver10/tptz/PanTiltSpaces/PositionGenericSpace";

    private readonly HttpClient _http;
    private readonly OnvifEndpoint _endpoint;
    private readonly Func<DateTimeOffset> _utcNow;

    private readonly SemaphoreSlim _resolveGate = new(1, 1);
    private volatile PtzTarget? _target;

    private long _clockOffsetTicks;

    public OnvifPtzClient(HttpClient http, OnvifEndpoint endpoint, Func<DateTimeOffset>? utcNow = null)
        => (_http, _endpoint, _utcNow) = (http, endpoint, utcNow ?? (() => DateTimeOffset.UtcNow));

    private sealed record PtzTarget(Uri PtzService, string ProfileToken, PtzRange? Range);

    public async Task<PtzRange?> DescribeAsync(CancellationToken cancellationToken)
        => (await ResolveAsync(cancellationToken).ConfigureAwait(false)).Range;

    public async Task<PtzStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        var target = await ResolveAsync(cancellationToken).ConfigureAwait(false);
        var reply = await CallForgettingOnFailureAsync(target.PtzService,
            new XElement(Tptz + "GetStatus", new XElement(Tptz + "ProfileToken", target.ProfileToken)),
            cancellationToken).ConfigureAwait(false);

        var status = reply.Element(Tptz + "PTZStatus");
        var panTilt = status?.Element(Tt + "Position")?.Element(Tt + "PanTilt");
        var moving = status?.Element(Tt + "MoveStatus")?.Element(Tt + "PanTilt")?.Value.Trim() switch
        {
            "MOVING" => true,
            "IDLE" => false,
            _ => (bool?)null,
        };
        return new PtzStatus(Coordinate(panTilt, "x"), Coordinate(panTilt, "y"), moving);
    }

    public async Task AbsoluteMoveAsync(double x, double y, CancellationToken cancellationToken)
    {
        var target = await ResolveAsync(cancellationToken).ConfigureAwait(false);
        if (target.Range is null)
        {
            throw new OnvifException($"the camera at {_endpoint} offers no absolute pan and tilt position");
        }

        await CallForgettingOnFailureAsync(target.PtzService,
            new XElement(Tptz + "AbsoluteMove",
                new XElement(Tptz + "ProfileToken", target.ProfileToken),
                new XElement(Tptz + "Position",
                    new XElement(Tt + "PanTilt",
                        new XAttribute("x", Number(x)),
                        new XAttribute("y", Number(y)),
                        new XAttribute("space", PositionGenericSpace)))),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<XElement> CallForgettingOnFailureAsync(Uri service, XElement operation, CancellationToken ct)
    {
        try
        {
            return await CallAsync(service, operation, ct).ConfigureAwait(false);
        }
        catch (OnvifException)
        {
            _target = null;
            throw;
        }
    }

    private async Task<PtzTarget> ResolveAsync(CancellationToken cancellationToken)
    {
        if (_target is { } known)
        {
            return known;
        }

        await _resolveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_target is { } raced)
            {
                return raced;
            }

            Interlocked.Exchange(ref _clockOffsetTicks,
                (await ReadClockOffsetAsync(cancellationToken).ConfigureAwait(false)).Ticks);

            var capabilities = await CallAsync(_endpoint.DeviceService,
                new XElement(Tds + "GetCapabilities", new XElement(Tds + "Category", "All")),
                cancellationToken).ConfigureAwait(false);

            var ptz = ServiceAddress(capabilities, "PTZ")
                ?? throw new OnvifException($"the camera at {_endpoint} offers no pan and tilt over ONVIF");
            var media = ServiceAddress(capabilities, "Media")
                ?? throw new OnvifException($"the camera at {_endpoint} lists no media service to find its profile in");

            var profiles = await CallAsync(media, new XElement(Trt + "GetProfiles"), cancellationToken)
                .ConfigureAwait(false);
            var profile = profiles.Elements(Trt + "Profiles")
                .FirstOrDefault(p => p.Element(Tt + "PTZConfiguration") is not null
                                  && !string.IsNullOrEmpty((string?)p.Attribute("token")))
                ?? throw new OnvifException($"no profile on the camera at {_endpoint} has pan and tilt configured");

            var nodeToken = profile.Element(Tt + "PTZConfiguration")!.Element(Tt + "NodeToken")?.Value.Trim();
            var node = string.IsNullOrEmpty(nodeToken)
                ? (await CallAsync(ptz, new XElement(Tptz + "GetNodes"), cancellationToken).ConfigureAwait(false))
                    .Elements(Tptz + "PTZNode").FirstOrDefault()
                : (await CallAsync(ptz, new XElement(Tptz + "GetNode", new XElement(Tptz + "NodeToken", nodeToken)),
                    cancellationToken).ConfigureAwait(false)).Element(Tptz + "PTZNode");

            var resolved = new PtzTarget(ptz, (string)profile.Attribute("token")!, AbsoluteRange(node));
            _target = resolved.Range is null ? null : resolved;
            return resolved;
        }
        finally
        {
            _resolveGate.Release();
        }
    }

    private static PtzRange? AbsoluteRange(XElement? node)
    {
        var space = node?.Element(Tt + "SupportedPTZSpaces")?.Elements(Tt + "AbsolutePanTiltPositionSpace")
            .FirstOrDefault(s => s.Element(Tt + "URI")?.Value.Trim() == PositionGenericSpace);
        if (space is null)
        {
            return null;
        }

        double? Bound(string axis, string end) => double.TryParse(space.Element(Tt + axis)?.Element(Tt + end)?.Value,
            NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;

        var range = new PtzRange(Bound("XRange", "Min") ?? -1, Bound("XRange", "Max") ?? 1,
            Bound("YRange", "Min") ?? -1, Bound("YRange", "Max") ?? 1);
        return range.MinX < range.MaxX && range.MinY < range.MaxY ? range : null;
    }

    private Uri? ServiceAddress(XElement capabilities, string service)
    {
        var raw = capabilities.Descendants(Tt + service).Elements(Tt + "XAddr").Select(e => e.Value.Trim())
            .FirstOrDefault(v => v.Length > 0);
        return raw is not null && Uri.TryCreate(raw, UriKind.RelativeOrAbsolute, out var advertised)
            ? _endpoint.Rebase(advertised)
            : null;
    }

    private static double? Coordinate(XElement? panTilt, string axis)
        => double.TryParse((string?)panTilt?.Attribute(axis), NumberStyles.Float, CultureInfo.InvariantCulture,
            out var v) && double.IsFinite(v) ? v : null;

    private async Task<TimeSpan> ReadClockOffsetAsync(CancellationToken cancellationToken)
    {
        try
        {
            var response = await CallAsync(_endpoint.DeviceService, new XElement(Tds + "GetSystemDateAndTime"),
                cancellationToken, authenticate: false).ConfigureAwait(false);
            var utc = response.Descendants(Tt + "UTCDateTime").FirstOrDefault();
            if (utc is null)
            {
                return TimeSpan.Zero;
            }

            int Part(string group, string name) => (int?)utc.Element(Tt + group)?.Element(Tt + name) ?? -1;
            var cameraNow = new DateTimeOffset(
                Part("Date", "Year"), Part("Date", "Month"), Part("Date", "Day"),
                Part("Time", "Hour"), Part("Time", "Minute"), Part("Time", "Second"), TimeSpan.Zero);
            return cameraNow - _utcNow();
        }
        catch (Exception ex) when (ex is OnvifException or ArgumentOutOfRangeException or FormatException)
        {
            return TimeSpan.Zero;
        }
    }

    private async Task<XElement> CallAsync(
        Uri service, XElement operation, CancellationToken cancellationToken, bool authenticate = true)
    {
        var envelope = new XElement(Soap + "Envelope",
            new XAttribute(XNamespace.Xmlns + "s", Soap),
            authenticate ? Header() : null,
            new XElement(Soap + "Body", operation));

        using var request = new HttpRequestMessage(HttpMethod.Post, service)
        {
            Content = new StringContent(envelope.ToString(SaveOptions.DisableFormatting), Encoding.UTF8,
                "application/soap+xml"),
        };

        string body;
        System.Net.HttpStatusCode status;
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            status = response.StatusCode;
            body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            throw new OnvifException($"the camera at {_endpoint} did not answer ({ex.Message})", ex);
        }

        XElement? reply;
        try
        {
            reply = XDocument.Parse(body).Root?.Element(Soap + "Body")?.Elements().FirstOrDefault();
        }
        catch (XmlException)
        {
            reply = null;
        }

        if (reply?.Name == Soap + "Fault")
        {
            throw new OnvifException(
                $"the camera at {_endpoint} refused {operation.Name.LocalName}: {Describe(reply)}");
        }

        if (reply is null || (int)status >= 300)
        {
            throw new OnvifException(
                $"the camera at {_endpoint} answered {operation.Name.LocalName} with HTTP {(int)status} and no SOAP reply");
        }

        return reply;
    }

    private static string Describe(XElement fault)
    {
        var reason = fault.Element(Soap + "Reason")?.Elements(Soap + "Text").FirstOrDefault()?.Value.Trim();
        var codes = fault.Descendants(Soap + "Value").Select(v => v.Value.Trim()).Where(v => v.Length > 0);
        var code = codes.LastOrDefault();
        return (reason, code) switch
        {
            ({ Length: > 0 }, { Length: > 0 }) => $"{reason} ({code})",
            ({ Length: > 0 }, _) => reason,
            (_, { Length: > 0 }) => code,
            _ => "no reason given",
        };
    }

    private XElement? Header()
    {
        if (_endpoint.Username is null)
        {
            return null;
        }

        var nonce = RandomNumberGenerator.GetBytes(16);
        var created = (_utcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _clockOffsetTicks))).UtcDateTime
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var digest = SHA1.HashData([.. nonce, .. Encoding.UTF8.GetBytes(created),
            .. Encoding.UTF8.GetBytes(_endpoint.Password ?? "")]);

        return new XElement(Soap + "Header",
            new XElement(Wsse + "Security",
                new XAttribute(XNamespace.Xmlns + "wsse", Wsse),
                new XAttribute(XNamespace.Xmlns + "wsu", Wsu),
                new XElement(Wsse + "UsernameToken",
                    new XElement(Wsse + "Username", _endpoint.Username),
                    new XElement(Wsse + "Password", new XAttribute("Type", PasswordDigestType),
                        Convert.ToBase64String(digest)),
                    new XElement(Wsse + "Nonce", new XAttribute("EncodingType", Base64EncodingType),
                        Convert.ToBase64String(nonce)),
                    new XElement(Wsu + "Created", created))));
    }

    private static string Number(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}
