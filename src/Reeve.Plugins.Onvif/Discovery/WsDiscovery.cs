using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Reeve.PluginAbstractions.Discovery;
using Reeve.Plugins.Shared.Onvif;

namespace Reeve.Plugins.Onvif.Discovery;

internal sealed class WsDiscovery
{
    public const string ProviderType = "ws-discovery";
    public const string CameraType = "NetworkVideoTransmitter";

    private const string Everyone = "urn:schemas-xmlsoap-org:ws:2005:04:discovery";
    private const string ScopePrefix = "onvif://www.onvif.org/";
    private const int MostAnswers = 256;
    private const int Probes = 2;
    private const int LongestName = 80;

    private static readonly XNamespace Discovery = "http://schemas.xmlsoap.org/ws/2005/04/discovery";
    private static readonly XNamespace Addressing = "http://schemas.xmlsoap.org/ws/2004/08/addressing";
    private static readonly XNamespace Network = "http://www.onvif.org/ver10/network/wsdl";

    public IPEndPoint Target { get; init; } = new(IPAddress.Parse("239.255.255.250"), 3702);

    public Func<IReadOnlyList<IPAddress>> Interfaces { get; init; } = LanInterfaces;

    public TimeSpan Window { get; init; } = TimeSpan.FromSeconds(3);

    public TimeSpan Repeat { get; init; } = TimeSpan.FromMilliseconds(200);

    public async Task<IReadOnlyList<DiscoveredCandidate>> FindAsync(string? ownHost, CancellationToken cancellationToken)
    {
        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        window.CancelAfter(Window);
        var found = await Task.WhenAll(Interfaces().Select(local => AskAsync(local, window.Token))).ConfigureAwait(false);
        return [.. found.SelectMany(candidates => candidates)
            .Where(candidate => !Equals(candidate.Metadata["address"], ownHost))
            .DistinctBy(candidate => candidate.Identifier)];
    }

    private async Task<IReadOnlyList<DiscoveredCandidate>> AskAsync(IPAddress local, CancellationToken window)
    {
        var found = new List<DiscoveredCandidate>();
        try
        {
            using var socket = new UdpClient(new IPEndPoint(local, 0));
            var id = $"urn:uuid:{Guid.NewGuid()}";
            await SendAsync(socket, Encoding.UTF8.GetBytes(Probe(id)), window).ConfigureAwait(false);
            for (var answers = 0; answers < MostAnswers; answers++)
            {
                var answer = await socket.ReceiveAsync(window).ConfigureAwait(false);
                found.AddRange(Read(Encoding.UTF8.GetString(answer.Buffer), id, answer.RemoteEndPoint.Address));
            }
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
        }

        return found;
    }

    private async Task SendAsync(UdpClient socket, byte[] probe, CancellationToken window)
    {
        for (var sent = 0; sent < Probes; sent++)
        {
            if (sent > 0)
            {
                await Task.Delay(Repeat, window).ConfigureAwait(false);
            }

            await socket.SendAsync(probe, Target, window).ConfigureAwait(false);
        }
    }

    private static string Probe(string id) =>
        new XElement(OnvifNames.Soap + "Envelope",
            new XAttribute(XNamespace.Xmlns + "s", OnvifNames.Soap),
            new XAttribute(XNamespace.Xmlns + "a", Addressing),
            new XAttribute(XNamespace.Xmlns + "d", Discovery),
            new XAttribute(XNamespace.Xmlns + "dn", Network),
            new XElement(OnvifNames.Soap + "Header",
                new XElement(Addressing + "Action", $"{Discovery.NamespaceName}/Probe"),
                new XElement(Addressing + "MessageID", id),
                new XElement(Addressing + "To", Everyone)),
            new XElement(OnvifNames.Soap + "Body",
                new XElement(Discovery + "Probe", new XElement(Discovery + "Types", $"dn:{CameraType}"))))
            .ToString(SaveOptions.DisableFormatting);

    public static IReadOnlyList<DiscoveredCandidate> Read(string answer, string probeId, IPAddress responder)
    {
        var envelope = OnvifXml.Parse(answer);
        return envelope.Child("Header").Text("RelatesTo") == probeId
            ? [.. envelope.Child("Body").Child("ProbeMatches").Children("ProbeMatch")
                .Select(match => ReadMatch(match, responder)).OfType<DiscoveredCandidate>()]
            : [];
    }

    private static DiscoveredCandidate? ReadMatch(XElement match, IPAddress responder)
    {
        var types = Words(match.Text("Types")).Select(type => type[(type.IndexOf(':') + 1)..]);
        var identity = match.Child("EndpointReference").Text("Address");
        var service = Words(match.Text("XAddrs"))
            .Select(address => Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri : null)
            .FirstOrDefault(uri => uri is { Scheme: "http" } && IsResponder(uri, responder));
        if (identity is null || service is null || !types.Contains(CameraType))
        {
            return null;
        }

        var scopes = Words(match.Text("Scopes")).ToList();
        var metadata = new Dictionary<string, object?>
        {
            ["serviceType"] = CameraType,
            ["address"] = responder.ToString(),
            ["port"] = service.Port,
            ["name"] = Scope(scopes, "name") ?? Scope(scopes, "hardware") ?? "ONVIF camera",
        };
        if (Scope(scopes, "hardware") is { } hardware)
        {
            metadata["product"] = hardware;
        }

        return new DiscoveredCandidate(ProviderType, Identifier(identity), SuggestedPluginTypeId: "onvif", metadata);
    }

    private static string Identifier(string identity) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..32];

    private static bool IsResponder(Uri service, IPAddress responder) =>
        IPAddress.TryParse(service.IdnHost.Trim('[', ']'), out var address) && address.Equals(responder);

    private static string? Scope(List<string> scopes, string kind)
    {
        var prefix = $"{ScopePrefix}{kind}/";
        var value = scopes.Find(scope => scope.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))?[prefix.Length..];
        return value is { Length: > 0 } ? OnvifText.Printable(Uri.UnescapeDataString(value), LongestName) : null;
    }

    private static string[] Words(string? text) => text?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];

    private static List<IPAddress> LanInterfaces() =>
        [.. NetworkInterface.GetAllNetworkInterfaces()
            .Where(card => card is { OperationalStatus: OperationalStatus.Up, SupportsMulticast: true }
                && card.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(card => card.GetIPProperties().UnicastAddresses.Select(unicast => unicast.Address))
            .Where(address => address.AddressFamily == AddressFamily.InterNetwork)];
}
