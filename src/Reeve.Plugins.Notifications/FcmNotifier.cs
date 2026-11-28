using Google.Apis.Auth.OAuth2;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Notifications;

public sealed partial class FcmNotifier
{
    private readonly IHttpEgress httpEgress;
    private readonly ILogger logger;
    private readonly ConcurrentDictionary<string, GoogleCredential> credentialCache = new();
    public const string Host = "fcm.googleapis.com";
    private const string FcmScope = "https://www.googleapis.com/auth/firebase.messaging";

    public FcmNotifier(IHttpEgress httpEgress, ILogger logger)
    {
        this.httpEgress = httpEgress;
        this.logger = logger;
    }

    public async Task SendAsync(
        string serviceAccountJson,
        IReadOnlyList<PushDeviceInfo> devices,
        string title,
        string message,
        CancellationToken cancellationToken,
        bool throwOnFailure = false,
        Func<Guid, Task>? onUnregisteredDevice = null)
    {
        if (string.IsNullOrWhiteSpace(serviceAccountJson))
        {
            if (throwOnFailure)
                throw new InvalidOperationException("The FCM service account JSON is empty.");
            logger.LogError("[FCM] Service account JSON is empty");
            return;
        }

        if (devices.Count == 0)
        {
            return;
        }

        ServiceAccount? serviceAccount;
        try
        {
            serviceAccount = JsonSerializer.Deserialize(serviceAccountJson, FcmJson.Default.ServiceAccount);
            if (serviceAccount?.ProjectId is null)
            {
                if (throwOnFailure)
                    throw new InvalidOperationException("The FCM service account JSON has no project_id.");
                logger.LogError("[FCM] Invalid service account JSON: missing project_id");
                return;
            }
        }
        catch (JsonException ex)
        {
            if (throwOnFailure)
                throw new InvalidOperationException($"The FCM service account JSON is not valid JSON: {ex.Message}");
            logger.LogError("[FCM] Invalid service account JSON: {Exception}", ex.Message);
            return;
        }

        var tasks = new List<Task>();

        foreach (var device in devices)
        {
            tasks.Add(SendToDeviceAsync(serviceAccountJson, serviceAccount.ProjectId, device, title, message, throwOnFailure, onUnregisteredDevice, cancellationToken));
        }

        if (tasks.Count > 0)
        {
            await PushFanOut.AwaitDevicesAsync("FCM", tasks);
        }
    }

    private async Task SendToDeviceAsync(
        string serviceAccountJson,
        string projectId,
        PushDeviceInfo device,
        string title,
        string message,
        bool throwOnFailure,
        Func<Guid, Task>? onUnregisteredDevice,
        CancellationToken cancellationToken)
    {
        try
        {
            var credential = credentialCache.GetOrAdd(serviceAccountJson, key =>
            {
                try
                {
                    return CredentialFactory.FromJson<ServiceAccountCredential>(key)
                        .ToGoogleCredential()
                        .CreateScoped(FcmScope);
                }
                catch (Exception ex)
                {
                    logger.LogError("[FCM] Failed to parse service account credentials: {Exception}", ex.Message);
                    throw;
                }
            });

            string accessToken;
            try
            {
                accessToken = await credential.UnderlyingCredential.GetAccessTokenForRequestAsync(
                    cancellationToken: cancellationToken);
            }
            catch (Exception ex) when (!throwOnFailure)
            {
                logger.LogError("[FCM] Failed to obtain access token: {Exception}", ex.Message);
                return;
            }

            var client = httpEgress.CreateHttpClient();
            var url = $"https://{Host}/v1/projects/{projectId}/messages:send";

            var payload = new FcmMessage
            {
                Message = new FcmMessageContent
                {
                    Token = device.Token,
                    Notification = new FcmNotification
                    {
                        Title = title,
                        Body = message
                    }
                }
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(payload, FcmJson.Default.FcmMessage)
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

            var response = await client.SendAsync(request, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                if (IsUnregisteredResponse(response.StatusCode, errorContent))
                {
                    logger.LogWarning("[FCM] Device {DeviceId} token is unregistered (404), removing it", device.Id);
                    if (onUnregisteredDevice != null)
                        await onUnregisteredDevice(device.Id);
                    if (throwOnFailure)
                        throw new PushDeviceUnregisteredException(
                            $"FCM reports device {device.Id} as unregistered; the device was removed.");
                    return;
                }
                if (throwOnFailure)
                    throw new InvalidOperationException(
                        $"FCM refused the notification to device {device.Id} with HTTP {(int)response.StatusCode}: {errorContent}");
                logger.LogError(
                    "[FCM] Failed to send push notification to device {DeviceId} (platform: {Platform}). Status: {StatusCode}. Error: {ErrorContent}",
                    device.Id,
                    device.Platform,
                    response.StatusCode,
                    errorContent);
            }
        }
        catch (Exception ex) when (!throwOnFailure)
        {
            logger.LogError(
                "[FCM] Exception sending push notification to device {DeviceId}: {Exception}",
                device.Id,
                ex.Message);
        }
    }

    internal static bool IsUnregisteredResponse(System.Net.HttpStatusCode status, string body) =>
        status == System.Net.HttpStatusCode.NotFound && body.Contains("UNREGISTERED", StringComparison.Ordinal);

    [JsonSerializable(typeof(ServiceAccount))]
    [JsonSerializable(typeof(FcmMessage))]
    private sealed partial class FcmJson : JsonSerializerContext;

    private sealed class ServiceAccount
    {
        [JsonPropertyName("project_id")]
        public string? ProjectId { get; init; }
    }

    private sealed class FcmMessage
    {
        [JsonPropertyName("message")]
        public required FcmMessageContent Message { get; init; }
    }

    private sealed class FcmMessageContent
    {
        [JsonPropertyName("token")]
        public required string Token { get; init; }

        [JsonPropertyName("notification")]
        public required FcmNotification Notification { get; init; }
    }

    private sealed class FcmNotification
    {
        [JsonPropertyName("title")]
        public required string Title { get; init; }

        [JsonPropertyName("body")]
        public required string Body { get; init; }
    }
}
