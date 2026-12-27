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

    public bool HasRenderer => !string.Equals(UpnpLocation, NoRenderer, StringComparison.OrdinalIgnoreCase);

    public static string DefaultUpnpLocation(string host) =>
        new UriBuilder(Uri.UriSchemeHttp, host, RendererPort, "/dmr").Uri.AbsoluteUri;

    public static bool IsHost(string value) => HostProblem(value) is null;

    public static string? HostProblem(string? value)
    {
        const string wrong = "The address of the TV is missing or is not a host name or IP address.";
        if (string.IsNullOrWhiteSpace(value)) return wrong;
        if (System.Net.IPAddress.TryParse(value, out var address))
            return string.Equals(address.ToString(), value, StringComparison.OrdinalIgnoreCase)
                ? null
                : "The address of the TV is ambiguous: written this way it is read as another address than it looks like. Write an IPv4 address as four plain decimal numbers, such as 192.0.2.20.";
        if (value.Split('.').All(part => part.Length > 0 && (char.IsAsciiDigit(part[0]) && part.All(char.IsAsciiLetterOrDigit))))
            return "The address of the TV is ambiguous: it looks like an IP address but is not one. Write an IPv4 address as four plain decimal numbers, such as 192.0.2.20.";
        return Uri.CheckHostName(value) is UriHostNameType.Dns ? null : wrong;
    }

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
        if (!System.Net.IPAddress.TryParse(wake, out var wakeAddress) || wakeAddress.AddressFamily is not System.Net.Sockets.AddressFamily.InterNetwork)
            return Fail("The address for switching on has to be an IPv4 address.", out error);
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
