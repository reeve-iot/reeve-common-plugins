using System.Net;
using System.Net.Sockets;

namespace Reeve.Plugins.Sonos;

internal sealed record SonosAddress(Uri? BaseUrl, string? Problem)
{
    internal const int Port = 1400;

    public static SonosAddress FromDevice(string? location)
    {
        if (!Uri.TryCreate(location, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp
            || uri.AbsolutePath != SonosSpeakerDescription.DescriptionPath)
            return Refuse("not the address of a speaker description");
        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0) return Refuse("not a plain address");
        if (uri.Port != Port) return Refuse($"not on port {Port}");
        if (!IPAddress.TryParse(uri.Host, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            return Refuse("not an IPv4 address");
        return KindNoSpeakerHas(ip) is { } kind
            ? Refuse(kind)
            : new SonosAddress(new Uri(uri.GetLeftPart(UriPartial.Authority)), null);
    }

    public static string? KindNoSpeakerHas(IPAddress address)
    {
        var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if (IPAddress.IsLoopback(ip)) return "a loopback address";
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return ip switch
            {
                _ when ip.Equals(IPAddress.IPv6Any) => "an unspecified address",
                { IsIPv6LinkLocal: true } => "a link-local address",
                { IsIPv6Multicast: true } => "a multicast address",
                _ => null,
            };

        return ip.GetAddressBytes() switch
        {
            [0, ..] => "an unspecified address",
            [169, 254, ..] => "a link-local address",
            [>= 224 and <= 239, ..] => "a multicast address",
            [255, 255, 255, 255] => "a broadcast address",
            [>= 240, ..] => "a reserved address",
            _ => null,
        };
    }

    private static SonosAddress Refuse(string problem) => new(null, problem);
}
