using System.Net;
using System.Net.Http;
using System.Text;
using System.Xml.Linq;

namespace Reeve.Plugins.DLNA;

internal enum DlnaService { AvTransport, RenderingControl }

internal sealed record DidlMeta(string? Title, string? Artist);

internal static class DlnaSoap
{
    public static string ServiceType(DlnaService s) => s switch
    {
        DlnaService.AvTransport => "urn:schemas-upnp-org:service:AVTransport:1",
        _ => "urn:schemas-upnp-org:service:RenderingControl:1",
    };

    public static (string Body, string SoapAction) BuildAction(
        DlnaService service, string action, params (string Name, string Value)[] args)
    {
        var st = ServiceType(service);
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        sb.Append("<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" ");
        sb.Append("s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>");
        sb.Append($"<u:{action} xmlns:u=\"{st}\">");
        foreach (var (n, v) in args)
            sb.Append($"<{n}>{System.Security.SecurityElement.Escape(v)}</{n}>");
        sb.Append($"</u:{action}></s:Body></s:Envelope>");
        return (sb.ToString(), $"\"{st}#{action}\"");
    }

    public static string? ReadResponseValue(string responseXml, string elementLocalName)
    {
        if (DlnaXml.TryParse(responseXml) is not { } doc) return null;
        return doc.Descendants().FirstOrDefault(e => e.Name.LocalName == elementLocalName)?.Value;
    }

    public static DidlMeta ParseDidlLite(string didl)
    {
        var doc = DlnaXml.TryParse(didl) ?? DlnaXml.TryParse(System.Net.WebUtility.HtmlDecode(didl));
        if (doc is null) return new DidlMeta(null, null);

        string? Local(string name) => Cap(doc.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value);
        return new DidlMeta(Local("title"), Local("artist") ?? Local("creator"));
    }

    internal const int MaxMetadataLength = 512;

    private static string? Cap(string? value) =>
        value is { Length: > MaxMetadataLength } ? value[..MaxMetadataLength] : value;

    public static double? ParseUpnpDuration(string? upnp)
    {
        if (string.IsNullOrWhiteSpace(upnp) || upnp == "NOT_IMPLEMENTED") return null;
        var parts = upnp.Split(':');
        if (parts.Length != 3) return null;
        if (!int.TryParse(parts[0], out var h)) return null;
        if (!int.TryParse(parts[1], out var m)) return null;
        if (!double.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture, out var s)) return null;
        if (h < 0 || m < 0 || m > 59 || s < 0 || s >= 60) return null;
        return h * 3600 + m * 60 + s;
    }
}

internal sealed class DlnaSoapInvoker(HttpClient http, DlnaHostGuard? hostGuard = null)
{
    private readonly DlnaHostGuard guard = hostGuard ?? DlnaHostGuard.Default;

    public DlnaDocuments Documents { get; } = new(http, hostGuard ?? DlnaHostGuard.Default);

    public async Task<string> InvokeAsync(
        string controlUrl, DlnaService service, string action,
        CancellationToken ct, params (string Name, string Value)[] args)
    {
        var (body, soapAction) = DlnaSoap.BuildAction(service, action, args);
        using var req = new HttpRequestMessage(HttpMethod.Post, controlUrl)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/xml"),
        };
        req.Headers.TryAddWithoutValidation("SOAPACTION", soapAction);
        req.Headers.ConnectionClose = true;
        using var resp = await http.SendAsync(req, ct);
        await guard.EnsureNotRedirectedAwayAsync(resp, new Uri(controlUrl), ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }
}
