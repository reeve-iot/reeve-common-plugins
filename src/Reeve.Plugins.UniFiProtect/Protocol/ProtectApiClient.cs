using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.UniFiProtect.Protocol;

internal sealed class ProtectApiClient : IDisposable
{
    internal const long MaxResponseBytes = 8 * 1024 * 1024;
    internal const string ApiKeyHeader = "X-API-KEY";

    private readonly HttpClient _http;
    private readonly Uri _apiBase;
    private readonly string _console;

    public ProtectApiClient(HttpClient http, ProtectConfiguration configuration)
    {
        _http = http;
        _apiBase = configuration.ApiBase;
        _console = configuration.BaseUri.Authority;
        if (_http.MaxResponseContentBufferSize > MaxResponseBytes)
        {
            _http.MaxResponseContentBufferSize = MaxResponseBytes;
        }

        _http.DefaultRequestHeaders.Add(ApiKeyHeader, configuration.ApiKey);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<string> GetApplicationVersionAsync(CancellationToken cancellationToken)
    {
        var info = await SendAsync(HttpMethod.Get, "meta/info", null, "the application information", cancellationToken)
            .ConfigureAwait(false);
        return (info as JsonObject)?.Text("applicationVersion")
            ?? throw new ProtectApiException($"The console at {_console} did not name its Protect version.");
    }

    public async Task<IReadOnlyList<JsonObject>> ListAsync(ProtectDeviceKind kind, CancellationToken cancellationToken)
    {
        var what = $"the list of {kind.Collection()}";
        var listed = await SendAsync(HttpMethod.Get, kind.Collection(), null, what, cancellationToken)
            .ConfigureAwait(false);
        return listed is JsonArray array
            ? array.OfType<JsonObject>().ToList()
            : throw new ProtectApiException($"The console at {_console} did not answer {what} with a list.");
    }

    public Task PatchAsync(ProtectDeviceKind kind, string id, JsonObject change, CancellationToken cancellationToken)
        => SendAsync(HttpMethod.Patch, $"{kind.Collection()}/{id}", change, $"the change to {kind.Singular()} {id}",
            cancellationToken);

    public async Task<JsonObject> GetRtspsStreamsAsync(string cameraId, CancellationToken cancellationToken)
    {
        var what = $"the RTSPS streams of camera {cameraId}";
        var streams = await SendAsync(HttpMethod.Get, $"cameras/{cameraId}/rtsps-stream", null, what, cancellationToken)
            .ConfigureAwait(false);
        return streams as JsonObject
            ?? throw new ProtectApiException($"The console at {_console} did not answer {what} with an object.");
    }

    private async Task<JsonNode?> SendAsync(
        HttpMethod method, string path, JsonObject? body, string what, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(_apiBase, path));
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw Refused(response.StatusCode, text, what);
            }

            return text.Length == 0 ? null : JsonNode.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new ProtectApiException($"The console at {_console} answered {what} with unreadable JSON.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new ProtectApiException($"The console at {_console} could not be reached for {what}: {Innermost(ex)}", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ProtectApiException($"The console at {_console} did not answer {what} in time.", ex);
        }
    }

    private ProtectApiException Refused(HttpStatusCode status, string body, string what)
    {
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new ProtectApiException(
                $"The console at {_console} refused the API key (HTTP {(int)status}) for {what}. "
              + "Create a key under Settings > Control Plane > Integrations and enter it again.");
        }

        var reason = ErrorText(body);
        return new ProtectApiException(
            $"The console at {_console} answered HTTP {(int)status} for {what}"
          + (reason is null ? "." : $": {reason}"));
    }

    private static string? ErrorText(string body)
    {
        try
        {
            var error = (JsonNode.Parse(body) as JsonObject)?.Text("error");
            return error is { Length: > 200 } ? error[..200] : error;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Innermost(Exception exception)
    {
        while (exception.InnerException is { } inner)
        {
            exception = inner;
        }

        return exception.Message;
    }

    public void Dispose() => _http.Dispose();
}
