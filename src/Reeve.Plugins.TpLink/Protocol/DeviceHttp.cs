using System.Net;
using System.Net.Http.Headers;

namespace Reeve.Plugins.TpLink.Protocol;

internal sealed record DeviceHttpReply(HttpStatusCode Status, byte[] Body, string? Session)
{
    public bool IsOk => Status == HttpStatusCode.OK;
}

internal sealed class DeviceHttp(HttpClient http, IPEndPoint endPoint, string contentType)
{
    private const string SessionCookie = "TP_SESSIONID";

    private readonly Uri root = new($"{Uri.UriSchemeHttp}://{endPoint}/");

    public IPAddress Address => endPoint.Address;

    public async Task<DeviceHttpReply> PostAsync(string path, byte[] body, string? session, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, path));
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        if (session is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", $"{SessionCookie}={session}");
        }

        try
        {
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var content = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            return new DeviceHttpReply(response.StatusCode, content, SessionOf(response));
        }
        catch (HttpRequestException ex)
        {
            throw new TpLinkUnreachableException($"The device at {Address} could not be reached: {ex.Message}", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TpLinkUnreachableException($"The device at {Address} did not answer in time.", ex);
        }
    }

    private static string? SessionOf(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies)
            ? cookies.SelectMany(cookie => cookie.Split(';', StringSplitOptions.TrimEntries))
                .FirstOrDefault(part => part.StartsWith(SessionCookie + "=", StringComparison.Ordinal))?[(SessionCookie.Length + 1)..]
            : null;
}
