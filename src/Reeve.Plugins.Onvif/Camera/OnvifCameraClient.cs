using System.Xml;
using System.Xml.Linq;
using Reeve.Plugins.Shared.Onvif;

namespace Reeve.Plugins.Onvif.Camera;

internal sealed class OnvifCameraClient(OnvifSoapClient soap, OnvifEndpoint endpoint, TimeSpan requestTimeout)
{
    private const int MostProfiles = 128;
    private const int MostPresets = 256;
    private const int MostRelays = 32;
    private const int LongestName = 80;
    private const int LongestToken = 64;

    private static readonly TimeSpan LongestDelay = TimeSpan.FromDays(1);
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(2);

    private readonly CameraAddresses _addresses = new(endpoint);

    public TimeSpan ClockOffset => soap.ClockOffset;

    public CameraAddresses Addresses => _addresses;

    public async Task<XElement> CallAsync(OnvifCall call, CancellationToken cancellationToken)
    {
        var timed = call with { Timeout = call.Timeout ?? requestTimeout };
        var used = soap.ClockOffset;
        try
        {
            return await soap.CallAsync(timed, cancellationToken).ConfigureAwait(false);
        }
        catch (OnvifAccessException)
        {
            await soap.ReadClockAsync(requestTimeout, cancellationToken).ConfigureAwait(false);
            if ((soap.ClockOffset - used).Duration() <= ClockTolerance)
            {
                throw;
            }
        }

        return await soap.CallAsync(timed, cancellationToken).ConfigureAwait(false);
    }

    private Task<XElement> CallAsync(Uri service, XElement operation, CancellationToken cancellationToken) =>
        CallAsync(new OnvifCall(service, operation), cancellationToken);

    public Task ReadClockAsync(CancellationToken cancellationToken) => soap.ReadClockAsync(requestTimeout, cancellationToken);

    public async Task<CameraServices> GetServicesAsync(CancellationToken cancellationToken)
    {
        CameraServices? listed = null;
        try
        {
            listed = ReadServices(await CallAsync(endpoint.DeviceService,
                new XElement(OnvifNames.Device + "GetServices", new XElement(OnvifNames.Device + "IncludeCapability", "false")),
                cancellationToken).ConfigureAwait(false));
            if (listed is { Events: not null, Ptz: not null } and ({ Media: not null } or { Media2: not null }))
            {
                return listed;
            }
        }
        catch (OnvifException ex) when (ex is not (OnvifAccessException or OnvifUnansweredException))
        {
        }

        try
        {
            var capabilities = ReadCapabilities(await CallAsync(endpoint.DeviceService,
                new XElement(OnvifNames.Device + "GetCapabilities", new XElement(OnvifNames.Device + "Category", "All")),
                cancellationToken).ConfigureAwait(false));
            return listed is null
                ? capabilities
                : listed with
                {
                    Media = listed.Media ?? capabilities.Media,
                    Ptz = listed.Ptz ?? capabilities.Ptz,
                    Events = listed.Events ?? capabilities.Events,
                };
        }
        catch (OnvifException) when (listed is not null)
        {
            return listed;
        }
    }

    private CameraServices ReadServices(XElement reply)
    {
        var addresses = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var service in reply.Children("Service"))
        {
            if (service.Text("Namespace") is { } name && service.Text("XAddr") is { } address)
            {
                addresses.TryAdd(name.TrimEnd('/'), address);
            }
        }

        Uri? At(XNamespace name) => _addresses.Service(addresses.GetValueOrDefault(name.NamespaceName));
        _addresses.LearnOwnPort(addresses.GetValueOrDefault(OnvifNames.Device.NamespaceName));
        return new CameraServices(
            endpoint.DeviceService, At(OnvifNames.Media), At(CameraNames.Media2), At(OnvifNames.Ptz), At(CameraNames.Events));
    }

    private CameraServices ReadCapabilities(XElement reply)
    {
        var capabilities = reply.Child("Capabilities");
        _addresses.LearnOwnPort(capabilities.Child("Device").Text("XAddr"));
        Uri? At(string name) => _addresses.Service(capabilities.Child(name).Text("XAddr"));
        return new CameraServices(endpoint.DeviceService, At("Media"), Media2: null, At("PTZ"), At("Events"));
    }

    public async Task<DeviceInformation> GetInformationAsync(CancellationToken cancellationToken)
    {
        var reply = await CallAsync(endpoint.DeviceService,
            new XElement(OnvifNames.Device + "GetDeviceInformation"), cancellationToken).ConfigureAwait(false);
        return new DeviceInformation(
            Name(reply.Text("Manufacturer")), Name(reply.Text("Model")), Name(reply.Text("SerialNumber")));
    }

    public async Task<IReadOnlyList<VideoProfile>> GetProfilesAsync(CameraServices services, CancellationToken cancellationToken)
    {
        if (services.Media2 is { } media2)
        {
            try
            {
                var operation = new XElement(CameraNames.Media2 + "GetProfiles",
                    new XElement(CameraNames.Media2 + "Type", "VideoSource"),
                    new XElement(CameraNames.Media2 + "Type", "VideoEncoder"),
                    new XElement(CameraNames.Media2 + "Type", "PTZ"));
                var found = ReadProfiles(await CallAsync(media2, operation, cancellationToken).ConfigureAwait(false), fromMedia2: true);
                if (found.Count > 0 || services.Media is null)
                {
                    return found;
                }
            }
            catch (OnvifException ex) when (services.Media is not null && ex is not OnvifAccessException)
            {
            }
        }

        return services.Media is { } media
            ? ReadProfiles(await CallAsync(media, new XElement(OnvifNames.Media + "GetProfiles"), cancellationToken)
                .ConfigureAwait(false), fromMedia2: false)
            : [];
    }

    private static List<VideoProfile> ReadProfiles(XElement reply, bool fromMedia2)
    {
        var profiles = new List<VideoProfile>();
        foreach (var profile in reply.Children("Profiles").Take(MostProfiles))
        {
            if ((string?)profile.Attribute("token") is not { Length: > 0 } token)
            {
                continue;
            }

            var parts = fromMedia2 ? profile.Child("Configurations") : profile;
            var suffix = fromMedia2 ? "" : "Configuration";
            var source = parts.Child(fromMedia2 ? "VideoSource" : "VideoSourceConfiguration");
            var encoder = parts.Child("VideoEncoder" + suffix);
            var ptz = parts.Child("PTZ" + suffix);
            var size = encoder.Child("Resolution");
            profiles.Add(new VideoProfile(token, Name(profile.Text("Name")) ?? token)
            {
                FromMedia2 = fromMedia2,
                Encoding = Name(encoder.Text("Encoding"))?.ToUpperInvariant(),
                Width = Pixels(size.Text("Width")),
                Height = Pixels(size.Text("Height")),
                Source = source.Text("SourceToken"),
                SourceConfiguration = (string?)source?.Attribute("token"),
                HasPtz = ptz is not null,
                PtzNode = ptz.Text("NodeToken"),
            });
        }

        return profiles;
    }

    private static int Pixels(string? text) => OnvifXml.Number(text) is { } value and >= 0 and <= 100_000 ? (int)value : 0;

    public async Task<Uri?> GetStreamAsync(CameraServices services, VideoProfile profile, CancellationToken cancellationToken)
    {
        if (profile.FromMedia2)
        {
            var modern = await CallAsync(services.Media2!,
                new XElement(CameraNames.Media2 + "GetStreamUri",
                    new XElement(CameraNames.Media2 + "Protocol", "RTSP"),
                    new XElement(CameraNames.Media2 + "ProfileToken", profile.Token)),
                cancellationToken).ConfigureAwait(false);
            return _addresses.Stream(modern.Text("Uri"));
        }

        var reply = await CallAsync(services.Media!,
            new XElement(OnvifNames.Media + "GetStreamUri",
                new XElement(OnvifNames.Media + "StreamSetup",
                    new XElement(OnvifNames.Schema + "Stream", "RTP-Unicast"),
                    new XElement(OnvifNames.Schema + "Transport", new XElement(OnvifNames.Schema + "Protocol", "RTSP"))),
                new XElement(OnvifNames.Media + "ProfileToken", profile.Token)),
            cancellationToken).ConfigureAwait(false);
        return _addresses.Stream(reply.Child("MediaUri").Text("Uri"));
    }

    public async Task<Uri?> GetSnapshotAsync(CameraServices services, VideoProfile profile, CancellationToken cancellationToken)
    {
        var (service, name) = profile.FromMedia2 ? (services.Media2!, CameraNames.Media2) : (services.Media!, OnvifNames.Media);
        var reply = await CallAsync(service,
            new XElement(name + "GetSnapshotUri", new XElement(name + "ProfileToken", profile.Token)),
            cancellationToken).ConfigureAwait(false);
        return _addresses.Service(profile.FromMedia2 ? reply.Text("Uri") : reply.Child("MediaUri").Text("Uri"));
    }

    public async Task<PtzOffer?> GetPtzAsync(Uri service, VideoProfile profile, CancellationToken cancellationToken)
    {
        var reply = await CallAsync(service,
            profile.PtzNode is { } token ? PtzMessages.GetNode(token) : PtzMessages.GetNodes(), cancellationToken)
            .ConfigureAwait(false);
        var node = reply.Child("PTZNode");
        IReadOnlyList<PtzPreset> presets = [];
        try
        {
            presets = await GetPresetsAsync(service, profile.Token, cancellationToken).ConfigureAwait(false);
        }
        catch (OnvifRefusedException)
        {
        }

        var offer = new PtzOffer(profile.Token, PtzMessages.AbsoluteRange(node), ReadZoomRange(node), presets);
        return offer.HasPosition || presets.Count > 0 ? offer : null;
    }

    private static ZoomRange? ReadZoomRange(XElement? node)
    {
        var space = node.Child("SupportedPTZSpaces").Children("AbsoluteZoomPositionSpace")
            .FirstOrDefault(s => s.Text("URI") == CameraNames.ZoomPositionSpace);
        if (space is null)
        {
            return null;
        }

        var range = new ZoomRange(PtzMessages.Bound(space, "XRange", "Min") ?? 0, PtzMessages.Bound(space, "XRange", "Max") ?? 1);
        return range.Min < range.Max ? range : null;
    }

    private async Task<IReadOnlyList<PtzPreset>> GetPresetsAsync(Uri service, string profileToken, CancellationToken cancellationToken)
    {
        var reply = await CallAsync(service,
            new XElement(OnvifNames.Ptz + "GetPresets", new XElement(OnvifNames.Ptz + "ProfileToken", profileToken)),
            cancellationToken).ConfigureAwait(false);
        var presets = new List<PtzPreset>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var preset in reply.Children("Preset").Take(MostPresets))
        {
            if ((string?)preset.Attribute("token") is not { Length: > 0 } token)
            {
                continue;
            }

            var name = Name(preset.Text("Name")) ?? token;
            var unique = names.Add(name) ? name : $"{name} ({token})";
            names.Add(unique);
            presets.Add(new PtzPreset(token, unique));
        }

        return presets;
    }

    public async Task<PtzPosition> GetPositionAsync(Uri service, string profileToken, CancellationToken cancellationToken)
    {
        var reply = await CallAsync(service, PtzMessages.GetStatus(profileToken), cancellationToken).ConfigureAwait(false);
        var status = reply.Child("PTZStatus");
        var panTilt = PtzMessages.ReadStatus(reply);
        var zooming = PtzMessages.Moving(status.Child("MoveStatus").Text("Zoom"));
        return new PtzPosition(panTilt, OnvifXml.Number((string?)status.Child("Position").Child("Zoom")?.Attribute("x")),
            panTilt.Moving is true || zooming is true ? true : panTilt.Moving ?? zooming);
    }

    public Task MoveAsync(
        Uri service, string profileToken, (double X, double Y)? panTilt, double? zoom, CancellationToken cancellationToken) =>
        CallAsync(service, PtzMessages.AbsoluteMove(profileToken,
            panTilt is { } aim ? PtzMessages.PanTilt(aim.X, aim.Y) : null,
            zoom is { } x
                ? new XElement(OnvifNames.Schema + "Zoom",
                    new XAttribute("x", OnvifXml.Number(x)), new XAttribute("space", CameraNames.ZoomPositionSpace))
                : null), cancellationToken);

    public Task GoToPresetAsync(Uri service, string profileToken, string presetToken, CancellationToken cancellationToken) =>
        CallAsync(service, new XElement(OnvifNames.Ptz + "GotoPreset",
            new XElement(OnvifNames.Ptz + "ProfileToken", profileToken),
            new XElement(OnvifNames.Ptz + "PresetToken", presetToken)), cancellationToken);

    public async Task<IReadOnlyList<RelayOutput>> GetRelaysAsync(CancellationToken cancellationToken)
    {
        var reply = await CallAsync(endpoint.DeviceService, new XElement(OnvifNames.Device + "GetRelayOutputs"), cancellationToken)
            .ConfigureAwait(false);
        return [.. reply.Children("RelayOutputs").Take(MostRelays)
            .Where(relay => (string?)relay.Attribute("token") is { Length: > 0 and <= LongestToken })
            .Select(relay => new RelayOutput(
                (string)relay.Attribute("token")!,
                relay.Child("Properties").Text("Mode") == "Monostable",
                Duration(relay.Child("Properties").Text("DelayTime"))))
            .DistinctBy(relay => relay.Token)];
    }

    public Task SetRelayAsync(string token, bool active, CancellationToken cancellationToken) =>
        CallAsync(endpoint.DeviceService, new XElement(OnvifNames.Device + "SetRelayOutputState",
            new XElement(OnvifNames.Device + "RelayOutputToken", token),
            new XElement(OnvifNames.Device + "LogicalState", active ? "active" : "inactive")), cancellationToken);

    public Task RestartAsync(CancellationToken cancellationToken) =>
        CallAsync(endpoint.DeviceService, new XElement(OnvifNames.Device + "SystemReboot"), cancellationToken);

    public static TimeSpan Duration(string? text)
    {
        try
        {
            var length = text is null ? TimeSpan.Zero : XmlConvert.ToTimeSpan(text);
            return length > TimeSpan.Zero && length <= LongestDelay ? length : TimeSpan.Zero;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            return TimeSpan.Zero;
        }
    }

    private static string? Name(string? text) =>
        text is null ? null : OnvifText.Printable(text, LongestName) is { Length: > 0 } name ? name : null;
}
