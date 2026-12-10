using System.Net;
using System.Text.Json;

namespace Reeve.Plugins.DiscordWebhook;

internal sealed record DiscordPostResult(bool Success, string? Error, TimeSpan? RetryAfter = null);

internal static class DiscordWebhookPoster
{
    private static string? ReadDiscordMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("message", out var message) ? message.GetString() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    internal const int MaxEmbedTitle = 256;
    internal const int MaxEmbedDescription = 4096;

    public static async Task<DiscordPostResult> PostAsync(
        HttpClient httpClient,
        IReadOnlyDictionary<string, string> config,
        string content,
        string? embedTitle,
        int? embedColor,
        CancellationToken cancellationToken)
    {
        if (!config.TryGetValue("WebhookUrl", out var configured) || string.IsNullOrWhiteSpace(configured))
            return new DiscordPostResult(false, "WebhookUrl is not configured.");
        if (!DiscordWebhookUrl.TryParse(configured, out var webhookUrl))
            return new DiscordPostResult(false, DiscordWebhookUrl.Invalid);

        var displayName = config.TryGetValue("DisplayName", out var dn) && !string.IsNullOrEmpty(dn) ? dn : "Reeve";
        var avatarUrl = config.TryGetValue("AvatarUrl", out var av) && !string.IsNullOrEmpty(av) ? av : null;

        var payload = DiscordPayload.Create(displayName, avatarUrl, content, embedTitle is not null
            ? new DiscordEmbed(Fit(embedTitle, MaxEmbedTitle), Fit(content, MaxEmbedDescription), embedColor)
            : null);

        try
        {
            using var response = await httpClient.PostAsync(webhookUrl, payload, cancellationToken);
            if (response.IsSuccessStatusCode)
                return new DiscordPostResult(true, null);

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var discordMessage = ReadDiscordMessage(body);

            var error = $"Discord returned HTTP {(int)response.StatusCode}" +
                        (discordMessage is not null ? $": {discordMessage}" : ".");
            return new DiscordPostResult(false, error, RetryAfter(response));
        }
        catch (OperationCanceledException)
        {
            return new DiscordPostResult(false, "The request was cancelled or timed out.");
        }
        catch (HttpRequestException ex)
        {
            return new DiscordPostResult(false, ex.Message);
        }
    }

    private static string Fit(string text, int max)
    {
        if (text.Length <= max)
            return text;
        var cut = max - 1;
        if (char.IsHighSurrogate(text[cut - 1]))
            cut--;
        return string.Concat(text.AsSpan(0, cut), "…");
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.TooManyRequests)
            return null;
        TimeSpan? bucket = response.Headers.TryGetValues("X-RateLimit-Reset-After", out var values) &&
            double.TryParse(values.FirstOrDefault(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds >= 0
            ? TimeSpan.FromSeconds(seconds)
            : null;
        var retryAfter = response.Headers.RetryAfter?.Delta;
        return bucket > retryAfter || retryAfter is null ? bucket : retryAfter;
    }
}
