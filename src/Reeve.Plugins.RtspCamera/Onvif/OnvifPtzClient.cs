using System.Xml.Linq;
using Reeve.Plugins.Shared.Onvif;

namespace Reeve.Plugins.RtspCamera.Onvif;

public sealed class OnvifPtzClient
{
    public const string PositionGenericSpace = PtzMessages.PositionGenericSpace;

    private readonly OnvifSoapClient _soap;
    private readonly OnvifEndpoint _endpoint;

    private readonly SemaphoreSlim _resolveGate = new(1, 1);
    private volatile PtzTarget? _target;

    public OnvifPtzClient(HttpClient http, OnvifEndpoint endpoint, Func<DateTimeOffset>? utcNow = null)
        => (_soap, _endpoint) = (new OnvifSoapClient(http, endpoint, utcNow ?? (() => DateTimeOffset.UtcNow)), endpoint);

    private sealed record PtzTarget(Uri PtzService, string ProfileToken, PtzRange? Range);

    public async Task<PtzRange?> DescribeAsync(CancellationToken cancellationToken)
        => (await ResolveAsync(cancellationToken).ConfigureAwait(false)).Range;

    public async Task<PtzStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        var target = await ResolveAsync(cancellationToken).ConfigureAwait(false);
        return PtzMessages.ReadStatus(await CallForgettingOnFailureAsync(
            target.PtzService, PtzMessages.GetStatus(target.ProfileToken), cancellationToken).ConfigureAwait(false));
    }

    public async Task AbsoluteMoveAsync(double x, double y, CancellationToken cancellationToken)
    {
        var target = await ResolveAsync(cancellationToken).ConfigureAwait(false);
        if (target.Range is null)
        {
            throw new OnvifException($"the camera at {_endpoint} offers no absolute pan and tilt position");
        }

        await CallForgettingOnFailureAsync(target.PtzService,
            PtzMessages.AbsoluteMove(target.ProfileToken, PtzMessages.PanTilt(x, y)), cancellationToken).ConfigureAwait(false);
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

    private Task<XElement> CallAsync(Uri service, XElement operation, CancellationToken cancellationToken)
        => _soap.CallAsync(new OnvifCall(service, operation), cancellationToken);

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

            await _soap.ReadClockAsync(timeout: null, cancellationToken).ConfigureAwait(false);

            var capabilities = await CallAsync(_endpoint.DeviceService,
                new XElement(OnvifNames.Device + "GetCapabilities", new XElement(OnvifNames.Device + "Category", "All")),
                cancellationToken).ConfigureAwait(false);

            var ptz = ServiceAddress(capabilities, "PTZ")
                ?? throw new OnvifException($"the camera at {_endpoint} offers no pan and tilt over ONVIF");
            var media = ServiceAddress(capabilities, "Media")
                ?? throw new OnvifException($"the camera at {_endpoint} lists no media service to find its profile in");

            var profiles = await CallAsync(media, new XElement(OnvifNames.Media + "GetProfiles"), cancellationToken)
                .ConfigureAwait(false);
            var profile = profiles.Children("Profiles")
                .FirstOrDefault(p => p.Child("PTZConfiguration") is not null
                                  && !string.IsNullOrEmpty((string?)p.Attribute("token")))
                ?? throw new OnvifException($"no profile on the camera at {_endpoint} has pan and tilt configured");

            var nodeToken = profile.Child("PTZConfiguration").Text("NodeToken");
            var node = await CallAsync(ptz,
                nodeToken is null ? PtzMessages.GetNodes() : PtzMessages.GetNode(nodeToken),
                cancellationToken).ConfigureAwait(false);

            var resolved = new PtzTarget(ptz, (string)profile.Attribute("token")!, PtzMessages.AbsoluteRange(node.Child("PTZNode")));
            _target = resolved.Range is null ? null : resolved;
            return resolved;
        }
        finally
        {
            _resolveGate.Release();
        }
    }

    private Uri? ServiceAddress(XElement capabilities, string service)
    {
        var raw = capabilities.Descendants().Where(e => e.Name.LocalName == service).Select(e => e.Text("XAddr"))
            .FirstOrDefault(address => address is not null);
        return raw is not null && Uri.TryCreate(raw, UriKind.RelativeOrAbsolute, out var advertised)
            ? _endpoint.Rebase(advertised)
            : null;
    }
}
