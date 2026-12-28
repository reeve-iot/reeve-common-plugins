using Reeve.Plugins.Shared.Onvif;

namespace Reeve.Plugins.Onvif.Camera;

internal sealed class CameraAddresses(OnvifEndpoint endpoint)
{
    private const int DefaultHttpPort = 80;

    private int _advertisedPort = -1;

    public void LearnOwnPort(string? advertisedDeviceService)
    {
        if (Uri.TryCreate(advertisedDeviceService, UriKind.Absolute, out var own) && own.Port > 0)
        {
            Volatile.Write(ref _advertisedPort, own.Port);
        }
    }

    public Uri? Service(string? advertised)
    {
        if (advertised is null || !Uri.TryCreate(advertised, UriKind.RelativeOrAbsolute, out var address))
        {
            return null;
        }

        var reachable = endpoint.Rebase(address);
        return address.IsAbsoluteUri && address.Scheme is "http" or "https"
            ? new UriBuilder(reachable) { Port = PortFor(address) }.Uri
            : reachable;
    }

    public Uri? Stream(string? advertised) =>
        Uri.TryCreate(advertised, UriKind.Absolute, out var address) && address.Scheme is "rtsp" or "rtsps"
            ? new UriBuilder(address) { Host = endpoint.Host, UserName = "", Password = "" }.Uri
            : null;

    private int PortFor(Uri address)
    {
        var own = Volatile.Read(ref _advertisedPort);
        return address.Port == own || (own < 0 && address.Port == DefaultHttpPort) ? endpoint.Port : address.Port;
    }
}
