using System.Net.Http.Headers;
using System.Text.Json;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Ntfy.IntegrationTests;

internal sealed class DirectEgress : IHttpEgress
{
    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) =>
        new() { Timeout = options?.Timeout ?? TimeSpan.FromSeconds(10) };
}

internal static class NtfySubscriber
{
    public static async Task<IReadOnlyList<JsonElement>> PollAsync(string serverUrl, string topic, string? token, string since = "all")
    {
        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{serverUrl.TrimEnd('/')}/{topic}/json?poll=1&since={since}");
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        return body.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Where(e => e.GetProperty("event").GetString() == "message")
            .ToList();
    }
}
