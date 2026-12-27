using System.Text;

namespace Reeve.Plugins.DenonAvr;

internal sealed record DenonAvrRequest(string PathAndQuery, IReadOnlyDictionary<string, string>? Form = null);

internal sealed class DenonAvrClient(HttpClient http, string host)
{
    public const string DeviceInfoPath = "/goform/Deviceinfo.xml";
    public const string CommandPath = "/goform/AppCommand.xml";
    public const string MainZoneStatusPath = "/goform/formMainZone_MainZoneXmlStatus.xml";
    public const string MainZonePath = "/goform/formMainZone_MainZoneXml.xml";
    public const string NowPlayingPath = "/goform/formNetAudio_StatusXml.xml";

    private const string ErrorPageTitle = "<title>Document Error";

    public static string ZoneStatusPath(int zone) =>
        zone == 1 ? MainZoneStatusPath : $"/goform/formZone{zone}_Zone{zone}XmlStatus.xml";

    public async Task<string?> TryGetAsync(int port, string path, CancellationToken ct)
    {
        using var response = await http.GetAsync(Url(port, path), ct);
        return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(ct) : null;
    }

    public async Task<string?> TryPostCommandsAsync(int port, IReadOnlyList<string> commands, CancellationToken ct)
    {
        using var content = new StringContent(DenonAvrXml.BuildCommandRequest(commands), Encoding.UTF8, "text/xml");
        using var response = await http.PostAsync(Url(port, CommandPath), content, ct);
        return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(ct) : null;
    }

    public async Task SendAsync(int port, DenonAvrRequest request, CancellationToken ct)
    {
        using var content = request.Form is null ? null : new FormUrlEncodedContent(request.Form);
        using var response = content is null
            ? await http.GetAsync(Url(port, request.PathAndQuery), ct)
            : await http.PostAsync(Url(port, request.PathAndQuery), content, ct);
        response.EnsureSuccessStatusCode();
        var answer = await response.Content.ReadAsStringAsync(ct);
        if (answer.Contains(ErrorPageTitle, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("it answered with an error page");
    }

    private Uri Url(int port, string pathAndQuery)
    {
        var separator = pathAndQuery.IndexOf('?', StringComparison.Ordinal);
        var builder = new UriBuilder(Uri.UriSchemeHttp, host, port)
        {
            Path = separator < 0 ? pathAndQuery : pathAndQuery[..separator],
        };
        if (separator >= 0) builder.Query = pathAndQuery[(separator + 1)..];
        return builder.Uri;
    }
}
