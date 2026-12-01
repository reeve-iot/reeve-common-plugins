using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using System.Text;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.Notifications;

public sealed class WebhookNotifier(IHttpEgress httpEgress, ILogger logger)
{
    private static readonly string[] AllowedMethodsSorted = ["DELETE", "GET", "PATCH", "POST", "PUT"];
    private static readonly HashSet<string> AllowedMethods = new(AllowedMethodsSorted, StringComparer.OrdinalIgnoreCase);
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly HashSet<string> BodylessMethods = new(["GET", "DELETE"], StringComparer.OrdinalIgnoreCase);

    public async Task SendAsync(string url, string method, string title, string message, string level, CancellationToken cancellationToken, bool throwOnFailure = false)
    {
        try
        {
            if (!AllowedMethods.Contains(method))
            {
                var reason = $"Webhook notification skipped: HTTP method '{method}' is not allowed. Allowed methods: {string.Join(", ", AllowedMethodsSorted)}.";
                if (throwOnFailure)
                {
                    throw new ArgumentException(reason);
                }

                logger.LogError("Webhook notification skipped: HTTP method '{Method}' is not allowed. Allowed methods: {Allowed}.", method, string.Join(", ", AllowedMethodsSorted));
                return;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out var parsedUri) ||
                (parsedUri.Scheme != Uri.UriSchemeHttp && parsedUri.Scheme != Uri.UriSchemeHttps))
            {
                if (throwOnFailure)
                {
                    throw new ArgumentException("Webhook notification skipped: URL scheme is not allowed. Only http and https are permitted.");
                }

                logger.LogError("Webhook notification skipped: URL scheme is not allowed. Only http and https are permitted.");
                return;
            }

            if (!string.IsNullOrEmpty(parsedUri.UserInfo))
            {
                if (throwOnFailure)
                {
                    throw new ArgumentException("Webhook notification skipped: URL contains embedded credentials.");
                }

                logger.LogError("Webhook notification skipped: URL contains embedded credentials.");
                return;
            }

            using var client = httpEgress.CreateHttpClient(new PluginHttpClientOptions { Timeout = RequestTimeout });
            var payload = new JsonObject
            {
                ["title"] = title,
                ["message"] = message,
                ["level"] = level,
                ["timestamp"] = DateTimeOffset.UtcNow
            };

            using var request = new HttpRequestMessage(new HttpMethod(method), url);
            if (!BodylessMethods.Contains(method))
            {
                request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            }

            using var response = await client.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();

            logger.LogDebug("Successfully sent webhook notification.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (throwOnFailure)
            {
                throw;
            }

            logger.LogError("Failed to send webhook notification ({ExceptionType}, HTTP {StatusCode}).",
                ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
        }
    }
}
