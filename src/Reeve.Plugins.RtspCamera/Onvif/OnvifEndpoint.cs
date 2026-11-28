namespace Reeve.Plugins.RtspCamera.Onvif;

public sealed record OnvifEndpoint(string Host, int Port, string? Username, string? Password)
{
    public Uri DeviceService => Service("/onvif/device_service", "");

    public Uri Rebase(Uri advertised)
    {
        if (advertised.IsAbsoluteUri)
        {
            return Service(advertised.AbsolutePath, advertised.Query);
        }

        var raw = advertised.OriginalString;
        var query = raw.IndexOf('?');
        return query < 0 ? Service(raw, "") : Service(raw[..query], raw[query..]);
    }

    private Uri Service(string path, string query)
        => new UriBuilder(Uri.UriSchemeHttp, Host, Port, path) { Query = query.TrimStart('?') }.Uri;

    public override string ToString() => new UriBuilder(Uri.UriSchemeHttp, Host, Port).Uri.Authority;
}
