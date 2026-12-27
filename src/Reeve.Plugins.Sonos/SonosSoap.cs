using System.Net;
using System.Net.Http;
using System.Text;
using System.Xml.Linq;

namespace Reeve.Plugins.Sonos;

internal sealed record SonosService(string Type, string ControlPath)
{
    public static readonly SonosService AvTransport =
        new("urn:schemas-upnp-org:service:AVTransport:1", "/MediaRenderer/AVTransport/Control");

    public static readonly SonosService RenderingControl =
        new("urn:schemas-upnp-org:service:RenderingControl:1", "/MediaRenderer/RenderingControl/Control");

    public static readonly SonosService ZoneGroupTopology =
        new("urn:schemas-upnp-org:service:ZoneGroupTopology:1", "/ZoneGroupTopology/Control");

    public static readonly SonosService ContentDirectory =
        new("urn:schemas-upnp-org:service:ContentDirectory:1", "/MediaServer/ContentDirectory/Control");
}

internal sealed class SonosUpnpException(string action, string errorCode)
    : Exception($"The speaker refused {action} with UPnP error {errorCode}.")
{
    public string ErrorCode { get; } = errorCode;
}

internal sealed class SonosSoapReply(XDocument document)
{
    public string? Value(string localName) => SonosXml.Text(document, localName);
}

internal static class SonosSoapEnvelope
{
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";

    public static (string Body, string SoapAction) Build(
        SonosService service, string action, IEnumerable<(string Name, string Value)> args)
    {
        XNamespace u = service.Type;
        var envelope = new XElement(Soap + "Envelope",
            new XAttribute(XNamespace.Xmlns + "s", Soap.NamespaceName),
            new XAttribute(Soap + "encodingStyle", "http://schemas.xmlsoap.org/soap/encoding/"),
            new XElement(Soap + "Body",
                new XElement(u + action,
                    new XAttribute(XNamespace.Xmlns + "u", service.Type),
                    args.Select(a => new XElement(a.Name, a.Value)))));
        return ("<?xml version=\"1.0\" encoding=\"utf-8\"?>" + envelope.ToString(SaveOptions.DisableFormatting),
            $"\"{service.Type}#{action}\"");
    }
}

internal sealed class SonosSoapClient(HttpClient http)
{
    public async Task<SonosSoapReply> InvokeAsync(
        Uri speaker, SonosService service, string action, CancellationToken ct, params (string Name, string Value)[] args)
    {
        var (body, soapAction) = SonosSoapEnvelope.Build(service, action, args);
        var url = new Uri(speaker, service.ControlPath);
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/xml"),
        };
        request.Headers.TryAddWithoutValidation("SOAPACTION", soapAction);
        using var response = await http.SendAsync(request, ct);
        EnsureSameHost(response, url);
        var text = await response.Content.ReadAsStringAsync(ct);
        var document = SonosXml.TryParse(text);

        if (response.StatusCode == HttpStatusCode.InternalServerError
            && document is not null && SonosXml.Text(document, "errorCode") is { Length: > 0 } code)
            throw new SonosUpnpException(action, code.Trim());

        response.EnsureSuccessStatusCode();
        return new SonosSoapReply(document
            ?? throw new InvalidDataException($"The speaker at {speaker.Host} answered {action} with something that is not XML."));
    }

    public async Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken ct)
    {
        var response = await http.GetAsync(url, ct);
        try
        {
            EnsureSameHost(response, url);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public async Task<string> GetStringAsync(Uri url, CancellationToken ct)
    {
        using var response = await GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct);
    }

    private static void EnsureSameHost(HttpResponseMessage response, Uri requested)
    {
        if (response.RequestMessage?.RequestUri is not { IsAbsoluteUri: true } final) return;
        if (string.Equals(final.IdnHost, requested.IdnHost, StringComparison.OrdinalIgnoreCase)) return;
        throw new HttpRequestException(
            $"The speaker at {requested.IdnHost} redirected to another host; the response was ignored.");
    }
}
