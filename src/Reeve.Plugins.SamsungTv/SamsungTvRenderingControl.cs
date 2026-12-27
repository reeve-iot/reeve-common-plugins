using System.Net.Http;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Reeve.Plugins.SamsungTv;

internal sealed class SamsungTvRenderingControl(HttpClient http, Uri controlUrl, int volumeMax)
{
    public const string ServiceType = "urn:schemas-upnp-org:service:RenderingControl:1";

    public int VolumeMax => volumeMax;

    public static async Task<SamsungTvRenderingControl?> ResolveAsync(HttpClient http, Uri location, CancellationToken ct)
    {
        var description = Parse(await GetAsync(http, location, ct).ConfigureAwait(false));
        var service = description?.Descendants().FirstOrDefault(e =>
            e.Name.LocalName == "service" && Child(e, "serviceType") == ServiceType);
        if (service is null || OnDevice(location, Child(service, "controlURL")) is not { } control) return null;

        var max = 100;
        if (OnDevice(location, Child(service, "SCPDURL")) is { } scpdUrl)
            max = VolumeMaximum(Parse(await GetAsync(http, scpdUrl, ct).ConfigureAwait(false))) ?? 100;
        return new SamsungTvRenderingControl(http, control, max);
    }

    internal static int? VolumeMaximum(XDocument? scpd)
    {
        var volume = scpd?.Descendants().FirstOrDefault(e => e.Name.LocalName == "stateVariable" && Child(e, "name") == "Volume");
        var maximum = volume?.Descendants().FirstOrDefault(e => e.Name.LocalName == "maximum")?.Value;
        return int.TryParse(maximum, out var max) && max > 0 ? max : null;
    }

    internal static int ToPercent(int volume, int max) =>
        Math.Clamp((int)Math.Round(volume * 100d / max, MidpointRounding.AwayFromZero), 0, 100);

    internal static int FromPercent(double percent, int max) =>
        (int)Math.Round(Math.Clamp(percent, 0d, 100d) * max / 100d, MidpointRounding.AwayFromZero);

    public async Task<int?> GetVolumeAsync(CancellationToken ct) =>
        int.TryParse(await ReadAsync("GetVolume", "CurrentVolume", ct).ConfigureAwait(false), out var volume)
            ? ToPercent(volume, volumeMax)
            : null;

    public async Task<bool?> GetMuteAsync(CancellationToken ct) =>
        await ReadAsync("GetMute", "CurrentMute", ct).ConfigureAwait(false) switch
        {
            "1" or "true" or "True" => true,
            "0" or "false" or "False" => false,
            _ => null,
        };

    public Task SetVolumeAsync(double percent, CancellationToken ct) =>
        InvokeAsync("SetVolume", ct, ("DesiredVolume", FromPercent(percent, volumeMax).ToString(System.Globalization.CultureInfo.InvariantCulture)));

    public Task SetMuteAsync(bool muted, CancellationToken ct) =>
        InvokeAsync("SetMute", ct, ("DesiredMute", muted ? "1" : "0"));

    private async Task<string?> ReadAsync(string action, string element, CancellationToken ct) =>
        Parse(await InvokeAsync(action, ct).ConfigureAwait(false))?.Descendants().FirstOrDefault(e => e.Name.LocalName == element)?.Value;

    private async Task<string> InvokeAsync(string action, CancellationToken ct, params (string Name, string Value)[] arguments)
    {
        var body = new StringBuilder()
            .Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>")
            .Append("<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" ")
            .Append("s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>")
            .Append($"<u:{action} xmlns:u=\"{ServiceType}\"><InstanceID>0</InstanceID><Channel>Master</Channel>");
        foreach (var (name, value) in arguments)
            body.Append($"<{name}>{System.Security.SecurityElement.Escape(value)}</{name}>");
        body.Append($"</u:{action}></s:Body></s:Envelope>");

        using var request = new HttpRequestMessage(HttpMethod.Post, controlUrl)
        {
            Content = new StringContent(body.ToString(), Encoding.UTF8, "text/xml"),
        };
        request.Headers.TryAddWithoutValidation("SOAPACTION", $"\"{ServiceType}#{action}\"");
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        EnsureSameHost(controlUrl, response);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private static async Task<string> GetAsync(HttpClient http, Uri url, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, ct).ConfigureAwait(false);
        EnsureSameHost(url, response);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private static void EnsureSameHost(Uri requested, HttpResponseMessage response)
    {
        if (response.RequestMessage?.RequestUri is { IsAbsoluteUri: true } final
            && !string.Equals(final.IdnHost, requested.IdnHost, StringComparison.OrdinalIgnoreCase))
            throw new HttpRequestException($"The TV at {requested.IdnHost} redirected to another host; the response was ignored.");
    }

    private static Uri? OnDevice(Uri location, string? reference) =>
        !string.IsNullOrWhiteSpace(reference) && Uri.TryCreate(location, reference.Trim(), out var url)
        && url.Scheme == Uri.UriSchemeHttp
        && string.Equals(url.IdnHost, location.IdnHost, StringComparison.OrdinalIgnoreCase)
            ? url
            : null;

    private static string? Child(XElement element, string name) =>
        element.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();

    private static XDocument? Parse(string xml)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return null;
        }
    }
}
