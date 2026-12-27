using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.Meross.Protocol;

internal sealed record MerossRequest(string Namespace, string Method, JsonObject Payload);

internal sealed class MerossClient(HttpClient http, string host, string key)
{
    private readonly Uri endpoint = new($"{Uri.UriSchemeHttp}://{host}/config");

    public Task<JsonObject> GetAsync(string @namespace, JsonObject payload, string? expectedUuid, CancellationToken cancellationToken) =>
        SendAsync(new MerossRequest(@namespace, MerossMethods.Get, payload), expectedUuid, cancellationToken);

    public async Task<JsonObject> SendAsync(MerossRequest request, string? expectedUuid, CancellationToken cancellationToken)
    {
        var message = MerossMessage.Build(
            request.Namespace, request.Method, request.Payload, key,
            MerossMessage.NewMessageId(), DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        using var content = new StringContent(message.ToJsonString(), Encoding.UTF8, new MediaTypeHeaderValue("application/json"));

        try
        {
            using var response = await http.PostAsync(endpoint, content, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new MerossTransportException(
                    $"The device answered {request.Namespace} with HTTP status {(int)response.StatusCode}.");
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return MerossMessage.ReadReply(text, request.Namespace, request.Method, expectedUuid);
        }
        catch (HttpRequestException ex)
        {
            throw new MerossTransportException($"The device at {host} could not be reached: {ex.Message}", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The device at {host} did not answer {request.Namespace} in time.", ex);
        }
    }
}
