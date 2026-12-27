using System.Buffers;
using System.Net;
using System.Net.Sockets;

namespace Reeve.Plugins.SamsungTv;

internal sealed record SamsungTvPorts(int Plain, int Tls, int Renderer)
{
    public static readonly SamsungTvPorts Default = new(SamsungTvSettings.PlainPort, SamsungTvSettings.TlsPort, SamsungTvSettings.RendererPort);

    public int For(bool tls) => tls ? Tls : Plain;
}

internal sealed record SamsungTvSettings(
    string Host, bool Tls, string? Token, string DeviceId, string Name, string? Model, string? Mac,
    string WakeAddress, string UpnpLocation)
{
    public const string HostKey = "host";
    public const string WakeAddressKey = "wakeAddress";
    public const string UpnpLocationKey = "upnpLocation";
    public const string PortKey = "port";
    public const string TokenKey = "token";
    public const string DeviceIdKey = "deviceId";
    public const string NameKey = "name";
    public const string ModelKey = "model";
    public const string MacKey = "mac";

    public const int TlsPort = 8002;
    public const int PlainPort = 8001;
    public const int RendererPort = 9197;
    public const string WholeNetwork = "255.255.255.255";
    public const string NoRenderer = "none";

    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");

    public bool HasRenderer => !string.Equals(UpnpLocation, NoRenderer, StringComparison.OrdinalIgnoreCase);

    public static string DefaultUpnpLocation(string host) =>
        new UriBuilder(Uri.UriSchemeHttp, host, RendererPort, "/dmr").Uri.AbsoluteUri;

    public bool IsSameTv(SamsungTvDeviceInfo info) =>
        string.Equals(info.Id, DeviceId, StringComparison.OrdinalIgnoreCase)
        || (TryParseMac(info.WifiMac, out var told)
            && (TryParseMac(Mac, out var paired) || TryParseMac(DeviceId, out paired)) && told.AsSpan().SequenceEqual(paired));

    public bool IsConfigOfThisTv(IReadOnlyDictionary<string, string> config) =>
        string.Equals(Text(config, DeviceIdKey), DeviceId, StringComparison.OrdinalIgnoreCase);

    public static string? HostProblem(string? value)
    {
        const string wrong = "The address of the TV is missing or is not a host name or IP address.";
        const string ambiguous = "The address of the TV is ambiguous or incomplete. Write an IPv4 address as four plain decimal numbers without leading zeros, such as 192.0.2.20.";
        const string nobody = "The address of the TV is a multicast, broadcast or unspecified address, which no single TV has. Enter the address of the TV.";
        if (string.IsNullOrWhiteSpace(value) || !System.Text.Ascii.IsValid(value)) return wrong;
        if (value.Contains(':'))
        {
            if (value.StartsWith('[') || !IPAddress.TryParse(value, out var v6)) return wrong;
            return IsOneDevice(v6) ? null : nobody;
        }
        if (EndsInNumber(value)) return !IsPlainIPv4(value, out var v4) ? ambiguous : IsOneDevice(v4) ? null : nobody;
        return Uri.CheckHostName(value) is UriHostNameType.Dns ? null : wrong;
    }

    private static bool EndsInNumber(string host)
    {
        var last = host.TrimEnd('.').Split('.')[^1];
        return last.Length > 0
            && (last.All(char.IsAsciiDigit)
                || (last.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && last.AsSpan(2).IndexOfAnyExcept(HexDigits) < 0));
    }

    private static bool IsPlainIPv4(string value, out IPAddress address) =>
        IPAddress.TryParse(value, out address!) && address.AddressFamily is AddressFamily.InterNetwork
        && string.Equals(address.ToString(), value, StringComparison.Ordinal);

    private static bool IsOneDevice(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily is AddressFamily.InterNetworkV6)
            return !address.IsIPv6Multicast && !address.Equals(IPAddress.IPv6Any);
        return address.GetAddressBytes()[0] is > 0 and < 224;
    }

    private static bool IsWakeAddress(string value) =>
        IsPlainIPv4(value, out var address) && (IsOneDevice(address) || address.Equals(IPAddress.Broadcast));

    public static bool TryParseMac(string? value, out byte[] mac)
    {
        mac = [];
        var hex = (value ?? "").Replace(":", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        if (hex.Length != 12) return false;
        try
        {
            var bytes = Convert.FromHexString(hex);
            if (Array.TrueForAll(bytes, b => b == 0) || Array.TrueForAll(bytes, b => b == 0xFF)) return false;
            mac = bytes;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static bool TryParse(IReadOnlyDictionary<string, string> config, out SamsungTvSettings? settings, out string? error)
    {
        settings = null;
        var host = Text(config, HostKey);
        if (HostProblem(host) is { } hostProblem)
            return Fail($"{hostProblem} Edit the instance and pair the TV.", out error);
        if (!int.TryParse(Text(config, PortKey), out var port) || port is not (TlsPort or PlainPort))
            return Fail($"The port of the TV has to be {TlsPort} or {PlainPort}. Edit the instance and pair the TV.", out error);
        var deviceId = Text(config, DeviceIdKey);
        if (deviceId is null)
            return Fail("The identifier of the TV is missing. Edit the instance and pair the TV.", out error);
        var mac = Text(config, MacKey);
        if (mac is not null && !TryParseMac(mac, out _))
            return Fail("The hardware address of the TV is not six bytes in hexadecimal, or it is all zeros or all ones.", out error);
        var wake = Text(config, WakeAddressKey) ?? WholeNetwork;
        if (!IsWakeAddress(wake))
            return Fail("The address for switching on has to be the IPv4 address of a device or a broadcast address, as four plain decimal numbers without leading zeros.", out error);
        var upnp = Text(config, UpnpLocationKey) ?? DefaultUpnpLocation(host!);
        if (!string.Equals(upnp, NoRenderer, StringComparison.OrdinalIgnoreCase)
            && !(Uri.TryCreate(upnp, UriKind.Absolute, out var location) && location.Scheme == Uri.UriSchemeHttp
                 && string.Equals(location.IdnHost, new UriBuilder(Uri.UriSchemeHttp, host!).Uri.IdnHost, StringComparison.OrdinalIgnoreCase)))
            return Fail($"The UPnP description has to be an http URL on the TV's own address, or '{NoRenderer}'.", out error);

        settings = new SamsungTvSettings(host!, port == TlsPort, Text(config, TokenKey), deviceId, Text(config, NameKey) ?? "Samsung TV",
            Text(config, ModelKey), mac, wake, upnp);
        error = null;
        return true;
    }

    private static string? Text(IReadOnlyDictionary<string, string> config, string key) =>
        config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static bool Fail(string message, out string? error)
    {
        error = message;
        return false;
    }
}
