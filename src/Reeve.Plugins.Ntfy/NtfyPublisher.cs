using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Ntfy;

internal static partial class NtfyPublisher
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly NtfyJson Json = new(new JsonSerializerOptions
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    public static HttpClient CreateClient(IHttpEgress egress) =>
        egress.CreateHttpClient(new PluginHttpClientOptions { Timeout = Timeout });

    public static async Task<NtfyPublishResult> PublishAsync(
        HttpClient client, NtfySettings settings, NtfyMessage message, CancellationToken cancellationToken)
    {
        var payload = new Payload(
            message.Topic,
            message.Message,
            message.Title is null ? null : Cut(message.Title, MaxTitleBytes),
            message.Priority,
            message.Tags is { Count: > 0 } ? message.Tags : null,
            message.Click);

        using var request = new HttpRequestMessage(HttpMethod.Post, settings.PublishUri)
        {
            Content = new ByteArrayContent(Fit(payload)) { Headers = { ContentType = new("application/json") } },
        };
        request.Headers.Authorization = settings.Authorization;

        try
        {
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
                return NtfyPublishResult.Ok(ReadString(body, "id"));

            return NtfyPublishResult.Failed(DescribeFailure(response.StatusCode, ReadString(body, "error")));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return NtfyPublishResult.Failed($"The ntfy server did not answer within {Timeout.TotalSeconds:0} seconds.");
        }
        catch (HttpRequestException ex)
        {
            return NtfyPublishResult.Failed($"Could not reach the ntfy server: {ex.Message}");
        }
        catch (PluginEgressNotAllowedException ex)
        {
            return NtfyPublishResult.Failed(ex.Message);
        }
    }

    private const int MaxMessageBytes = 4095;
    private const int MaxBodyBytes = 8191;
    private const int MaxTitleBytes = 1024;
    private const string Ellipsis = "…";

    private static byte[] Fit(Payload payload)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, Json.Payload);
        if (Fits(payload, body))
            return body;

        var runes = payload.Message.EnumerateRunes().ToArray();
        var (low, high) = (0, runes.Length - 1);
        var best = Serialize(payload, runes, 0);
        while (low <= high)
        {
            var mid = (low + high + 1) / 2;
            var candidate = Serialize(payload, runes, mid);
            if (Fits(payload with { Message = Prefix(runes, mid) }, candidate))
                (best, low) = (candidate, mid + 1);
            else
                high = mid - 1;
        }

        return best;
    }

    private static bool Fits(Payload payload, byte[] body) =>
        body.Length <= MaxBodyBytes && Encoding.UTF8.GetByteCount(payload.Message) <= MaxMessageBytes;

    private static byte[] Serialize(Payload payload, Rune[] runes, int count) =>
        JsonSerializer.SerializeToUtf8Bytes(payload with { Message = Prefix(runes, count) }, Json.Payload);

    private static string Prefix(Rune[] runes, int count) =>
        string.Concat(runes.Take(count).Select(r => r.ToString())) + Ellipsis;

    private static string Cut(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
            return text;
        var budget = maxBytes - Encoding.UTF8.GetByteCount(Ellipsis);
        var used = 0;
        var kept = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            used += rune.Utf8SequenceLength;
            if (used > budget)
                break;
            kept.Append(rune.ToString());
        }

        return kept + Ellipsis;
    }

    private static string DescribeFailure(HttpStatusCode status, string? serverError)
    {
        var hint = (int)status is >= 300 and < 400
            ? " The server redirected the request, which is not followed for a publish; use the address it redirects to, often https://."
            : string.Empty;
        hint += status switch
        {
            HttpStatusCode.Unauthorized => " The server rejected the credentials.",
            HttpStatusCode.Forbidden => " The credentials may not publish to this topic.",
            HttpStatusCode.TooManyRequests => " The server is rate-limiting this client.",
            _ => string.Empty,
        };
        var detail = string.IsNullOrWhiteSpace(serverError) ? string.Empty : $": {serverError}";
        return $"ntfy returned HTTP {(int)status}{detail}.{hint}";
    }

    private static string? ReadString(string body, string property)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty(property, out var value)
                   && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [JsonSerializable(typeof(Payload))]
    private sealed partial class NtfyJson : JsonSerializerContext;

    private sealed record Payload(
        [property: JsonPropertyName("topic")] string Topic,
        [property: JsonPropertyName("message")] string Message,
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("priority")] int? Priority,
        [property: JsonPropertyName("tags")] IReadOnlyList<string>? Tags,
        [property: JsonPropertyName("click")] string? Click);
}
