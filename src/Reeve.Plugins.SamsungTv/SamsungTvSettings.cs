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
        info.Id is null || string.Equals(info.Id, DeviceId, StringComparison.OrdinalIgnoreCase)
        || (TryParseMac(info.WifiMac, out var told) && TryParseMac(Mac, out var paired) && told.AsSpan().SequenceEqual(paired));

    public static string? HostProblem(string? value)
    {
        const string wrong = "The address of the TV is missing or is not a host name or IP address.";
        const string ambiguous = "The address of the TV is ambiguous or incomplete. Write an IPv4 address as four plain decimal numbers without leading zeros, such as 192.0.2.20.";
        if (string.IsNullOrWhiteSpace(value) || !System.Text.Ascii.IsValid(value)) return wrong;
        if (value.Contains(':'))
            return IPAddress.TryParse(value, out var v6) && v6.AddressFamily is AddressFamily.InterNetworkV6 && !value.StartsWith('[') ? null : wrong;
        if (EndsInNumber(value)) return IsPlainIPv4(value) ? null : ambiguous;
        return Uri.CheckHostName(value) is UriHostNameType.Dns ? null : wrong;
    }

    private static bool EndsInNumber(string host)
    {
        var last = host.TrimEnd('.').Split('.')[^1];
        return last.Length > 0
            && (last.All(char.IsAsciiDigit)
                || (last.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && last.AsSpan(2).IndexOfAnyExcept(HexDigits) < 0));
    }

    private static bool IsPlainIPv4(string value) =>
        IPAddress.TryParse(value, out var address) && address.AddressFamily is AddressFamily.InterNetwork
        && string.Equals(address.ToString(), value, StringComparison.Ordinal);

    public static bool TryParseMac(string? value, out byte[] mac)
    {
        mac = [];
        var hex = (value ?? "").Replace(":", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        if (hex.Length != 12) return false;
        try
        {
            mac = Convert.FromHexString(hex);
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
            return Fail("The hardware address of the TV is not six bytes in hexadecimal.", out error);
        var wake = Text(config, WakeAddressKey) ?? WholeNetwork;
        if (!IsPlainIPv4(wake))
            return Fail("The address for switching on has to be an IPv4 address of four plain decimal numbers without leading zeros.", out error);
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
