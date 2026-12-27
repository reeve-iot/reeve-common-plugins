using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Reeve.Plugins.Onvif.Camera;
using Reeve.Plugins.Shared.Onvif;

namespace Reeve.Plugins.Onvif.Events;

internal sealed class EventSubscription
{
    private const string EventActions = "http://www.onvif.org/ver10/events/wsdl/";
    private const string ManagerActions = "http://docs.oasis-open.org/wsn/bw-2/SubscriptionManager/";
    private const int MessageLimit = 100;

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan RenewPause = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ShortestHold = TimeSpan.FromSeconds(1);

    private readonly OnvifCameraClient _camera;
    private readonly TimeProvider _clock;
    private readonly Uri _service;
    private readonly string _advertised;
    private readonly IReadOnlyList<XElement> _parameters;

    private TimeSpan _granted;
    private DateTimeOffset _expires;
    private DateTimeOffset _renewNotBefore;

    private EventSubscription(
        OnvifCameraClient camera, TimeProvider clock, Uri service, string advertised, IReadOnlyList<XElement> parameters)
    {
        (_camera, _clock, _service, _advertised, _parameters) = (camera, clock, service, advertised, parameters);
        Extend(Lifetime);
        _granted = Lifetime;
    }

    public static async Task<IReadOnlySet<CameraSignal>> ReadAnnouncedAsync(
        OnvifCameraClient camera, Uri events, CancellationToken cancellationToken) =>
        EventMessages.Announced(await camera.CallAsync(new OnvifCall(events, new XElement(CameraNames.Events + "GetEventProperties"))
        {
            Address = new OnvifAddress($"{EventActions}EventPortType/GetEventPropertiesRequest", events.ToString(), []),
        }, cancellationToken).ConfigureAwait(false));

    public static async Task<EventSubscription> CreateAsync(
        OnvifCameraClient camera, Uri events, TimeProvider clock, CancellationToken cancellationToken)
    {
        var reply = await camera.CallAsync(new OnvifCall(events,
            new XElement(CameraNames.Events + "CreatePullPointSubscription",
                new XElement(CameraNames.Events + "InitialTerminationTime", XmlConvert.ToString(Lifetime))))
        {
            Address = new OnvifAddress($"{EventActions}EventPortType/CreatePullPointSubscriptionRequest", events.ToString(), []),
        }, cancellationToken).ConfigureAwait(false);

        var reference = reply.Child("SubscriptionReference");
        var advertised = reference.Text("Address");
        var service = camera.Addresses.Service(advertised)
            ?? throw new OnvifException("the camera accepted a subscription for events and named no address for it");
        var parameters = (reference.Child("ReferenceParameters")?.Elements() ?? [])
            .Concat(reference.Child("ReferenceProperties")?.Elements() ?? [])
            .Select(AsHeader).ToList();
        var subscription = new EventSubscription(camera, clock, service, advertised!, parameters);
        subscription.ReadExpiry(reply);
        subscription._granted = subscription.Remaining;
        return subscription;
    }

    private static XElement AsHeader(XElement parameter)
    {
        var header = new XElement(parameter);
        header.SetAttributeValue(OnvifNames.Addressing + "IsReferenceParameter", "true");
        return header;
    }

    private TimeSpan Remaining => _expires - _clock.GetUtcNow();

    public TimeSpan Hold(TimeSpan wanted)
    {
        var longest = _granted / 2 > ShortestHold ? _granted / 2 : ShortestHold;
        return wanted < longest ? wanted : longest;
    }

    public Task SynchronizeAsync(TimeSpan patience, CancellationToken cancellationToken) =>
        SendAsync(new XElement(CameraNames.Events + "SetSynchronizationPoint"),
            $"{EventActions}PullPointSubscription/SetSynchronizationPointRequest", patience, cancellationToken);

    public async Task<XElement> PullAsync(TimeSpan hold, TimeSpan patience, CancellationToken cancellationToken)
    {
        var reply = await SendAsync(
            new XElement(CameraNames.Events + "PullMessages",
                new XElement(CameraNames.Events + "Timeout", XmlConvert.ToString(hold)),
                new XElement(CameraNames.Events + "MessageLimit", MessageLimit)),
            $"{EventActions}PullPointSubscription/PullMessagesRequest", hold + patience, cancellationToken).ConfigureAwait(false);
        ReadExpiry(reply);
        return reply;
    }

    public async Task RenewWhenDueAsync(CancellationToken cancellationToken)
    {
        if (Remaining > _granted / 2 || _clock.GetUtcNow() < _renewNotBefore)
        {
            return;
        }

        _renewNotBefore = _clock.GetUtcNow() + (_granted / 4 < RenewPause ? _granted / 4 : RenewPause);
        var reply = await SendAsync(
            new XElement(CameraNames.Notification + "Renew",
                new XElement(CameraNames.Notification + "TerminationTime", XmlConvert.ToString(Lifetime))),
            $"{ManagerActions}RenewRequest", null, cancellationToken).ConfigureAwait(false);
        _renewNotBefore = default;
        Extend(_granted);
        ReadExpiry(reply);
    }

    public Task CancelAsync(CancellationToken cancellationToken) =>
        SendAsync(new XElement(CameraNames.Notification + "Unsubscribe"), $"{ManagerActions}UnsubscribeRequest", null, cancellationToken);

    private Task<XElement> SendAsync(XElement operation, string action, TimeSpan? timeout, CancellationToken cancellationToken) =>
        _camera.CallAsync(new OnvifCall(_service, operation)
        {
            Address = new OnvifAddress(action, _advertised, _parameters),
            Timeout = timeout,
        }, cancellationToken);

    private void ReadExpiry(XElement reply)
    {
        if (Moment(reply.Text("CurrentTime")) is { } now && Moment(reply.Text("TerminationTime")) is { } end && end > now)
        {
            var left = end - now;
            Extend(left < Lifetime ? left : Lifetime);
        }
    }

    private void Extend(TimeSpan left) => _expires = _clock.GetUtcNow() + left;

    private static DateTimeOffset? Moment(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var moment) ? moment : null;
}
