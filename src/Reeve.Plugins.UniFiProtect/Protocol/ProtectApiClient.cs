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
    private readonly string _apiKey;
    private readonly bool _pinned;

    public ProtectApiClient(HttpClient http, ProtectConfiguration configuration)
    {
        _http = http;
        _apiBase = configuration.ApiBase;
        _console = configuration.BaseUri.Authority;
        _apiKey = configuration.ApiKey;
        _pinned = configuration.PinnedCertSha256 is not null;
        if (_http.MaxResponseContentBufferSize > MaxResponseBytes)
        {
            _http.MaxResponseContentBufferSize = MaxResponseBytes;
        }

        _http.DefaultRequestHeaders.Add(ApiKeyHeader, configuration.ApiKey);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<string> GetApplicationVersionAsync(CancellationToken cancellationToken)
    {
        var info = await ReadAsync("meta/info", "the application information", cancellationToken)
            .ConfigureAwait(false);
        return (info as JsonObject)?.Text("applicationVersion")
            ?? throw new ProtectApiException($"The console at {_console} did not name its Protect version.");
    }

    public async Task<IReadOnlyList<JsonObject>> ListAsync(ProtectDeviceKind kind, CancellationToken cancellationToken)
    {
        var what = $"the list of {kind.Collection()}";
        var listed = await ReadAsync(kind.Collection(), what, cancellationToken)
            .ConfigureAwait(false);
        return listed is JsonArray array
            ? array.OfType<JsonObject>().ToList()
            : throw new ProtectApiException($"The console at {_console} did not answer {what} with a list.");
    }

    public async Task<JsonObject> GetAsync(ProtectDeviceKind kind, string id, CancellationToken cancellationToken)
    {
        var what = $"the settings of {kind.Singular()} {id}";
        return await ReadAsync($"{kind.Collection()}/{id}", what, cancellationToken).ConfigureAwait(false) as JsonObject
            ?? throw new ProtectApiException($"The console at {_console} did not answer {what} with an object.");
    }

    public async Task PatchAsync(
        ProtectDeviceKind kind, string id, JsonObject change, CancellationToken cancellationToken)
    {
        var what = $"the change to {kind.Singular()} {id}";
        var answer = await SendAsync(HttpMethod.Patch, $"{kind.Collection()}/{id}", change, what, cancellationToken)
            .ConfigureAwait(false);
        if (!NamesDevice(answer, id))
        {
            throw new ProtectApiException(
                $"The console at {_console} answered {what} with something other than the device.", mayHaveRun: true);
        }
    }

    private static bool NamesDevice(string answer, string id)
    {
        try
        {
            return (JsonNode.Parse(answer) as JsonObject)?.Text("id") == id;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public async Task<JsonObject> GetRtspsStreamsAsync(string cameraId, CancellationToken cancellationToken)
    {
        var what = $"the RTSPS streams of camera {cameraId}";
        var streams = await ReadAsync($"cameras/{cameraId}/rtsps-stream", what, cancellationToken)
            .ConfigureAwait(false);
        return streams as JsonObject
            ?? throw new ProtectApiException($"The console at {_console} did not answer {what} with an object.");
    }

    private async Task<JsonNode?> ReadAsync(string path, string what, CancellationToken cancellationToken)
    {
        var text = await SendAsync(HttpMethod.Get, path, null, what, cancellationToken).ConfigureAwait(false);
        try
        {
            return text.Length == 0 ? null : JsonNode.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new ProtectApiException($"The console at {_console} answered {what} with unreadable JSON.", ex);
        }
    }

    private async Task<string> SendAsync(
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

            return text;
        }
        catch (HttpRequestException ex)
        {
            throw new ProtectApiException(
                ProtectTransport.CertificateRefusal(ex, _console, _pinned)
                ?? $"The console at {_console} could not be reached for {what}: {ProtectTransport.Cause(ex)}",
                ex, mayHaveRun: !FailedBeforeSending(ex));
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ProtectApiException($"The console at {_console} did not answer {what} in time.", ex, mayHaveRun: true);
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
          + (reason is null ? "." : $": {reason}"),
            mayHaveRun: status is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout);
    }

    private static bool FailedBeforeSending(HttpRequestException exception) => exception.HttpRequestError
        is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
        or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError;

    private string? ErrorText(string body)
    {
        try
        {
            var error = (JsonNode.Parse(body) as JsonObject)?.Text("error");
            if (error?.Contains(_apiKey, StringComparison.OrdinalIgnoreCase) is true)
            {
                return null;
            }

            return error is { Length: > 200 } ? error[..200] : error;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Dispose() => _http.Dispose();
}
