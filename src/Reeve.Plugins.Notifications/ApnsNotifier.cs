using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Notifications;

public sealed partial class ApnsNotifier
{
    private readonly IHttpEgress httpEgress;
    private readonly ILogger logger;
    private readonly ConcurrentDictionary<string, ApnsTokenCache> tokenCache = new();
    public const string Host = "api.push.apple.com";
    private const int TokenExpireSeconds = 3600;

    public ApnsNotifier(IHttpEgress httpEgress, ILogger logger)
    {
        this.httpEgress = httpEgress;
        this.logger = logger;
    }

    public async Task SendAsync(
        string p8Key,
        string keyId,
        string teamId,
        string bundleId,
        IReadOnlyList<PushDeviceInfo> devices,
        string title,
        string message,
        Func<Guid, Task>? onUnregisteredDevice = null,
        bool throwOnFailure = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(p8Key))
        {
            if (throwOnFailure)
                throw new InvalidOperationException("The APNs P8 key is empty.");
            logger.LogError("[APNs] P8 key is empty");
            return;
        }

        if (string.IsNullOrWhiteSpace(keyId) || string.IsNullOrWhiteSpace(teamId) || string.IsNullOrWhiteSpace(bundleId))
        {
            if (throwOnFailure)
                throw new InvalidOperationException("The APNs key ID, team ID and bundle ID must all be configured.");
            logger.LogError("[APNs] Missing required APNs configuration (keyId, teamId, bundleId)");
            return;
        }

        if (devices.Count == 0)
        {
            return;
        }

        var iosDevices = devices.Where(d => d.Platform.Equals("ios", StringComparison.OrdinalIgnoreCase)).ToList();
        if (iosDevices.Count == 0)
        {
            if (throwOnFailure)
                throw new InvalidOperationException("The user has no registered iOS push device.");
            return;
        }

        var tasks = new List<Task>();
        foreach (var device in iosDevices)
        {
            tasks.Add(SendToDeviceAsync(p8Key, keyId, teamId, bundleId, device, title, message, onUnregisteredDevice, throwOnFailure, cancellationToken));
        }

        if (tasks.Count > 0)
        {
            await PushFanOut.AwaitDevicesAsync("APNs", tasks);
        }
    }

    private async Task SendToDeviceAsync(
        string p8Key,
        string keyId,
        string teamId,
        string bundleId,
        PushDeviceInfo device,
        string title,
        string message,
        Func<Guid, Task>? onUnregisteredDevice,
        bool throwOnFailure,
        CancellationToken cancellationToken)
    {
        try
        {
            var token = GetOrGenerateToken(p8Key, keyId, teamId);
            if (string.IsNullOrEmpty(token))
            {
                if (throwOnFailure)
                    throw new InvalidOperationException("The APNs P8 key could not sign a token.");
                logger.LogError("[APNs] Failed to generate JWT token for device {DeviceId}", device.Id);
                return;
            }

            var client = httpEgress.CreateHttpClient();
            var url = $"https://{Host}/3/device/{device.Token}";

            var payload = new ApnsPayload
            {
                Aps = new ApnsAlert
                {
                    Alert = new ApnsAlertContent
                    {
                        Title = title,
                        Body = message
                    },
                    Badge = 1,
                    Sound = "default"
                }
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(payload, ApnsJson.Default.ApnsPayload),
                Version = System.Net.HttpVersion.Version20,
                VersionPolicy = System.Net.Http.HttpVersionPolicy.RequestVersionOrHigher
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add("apns-topic", bundleId);
            request.Headers.Add("apns-push-type", "alert");

            var response = await client.SendAsync(request, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                await HandleRejectionAsync(response, device, onUnregisteredDevice, throwOnFailure, cancellationToken);
            }
        }
        catch (Exception ex) when (!throwOnFailure)
        {
            logger.LogError(
                "[APNs] Exception sending push notification to device {DeviceId}: {Exception}",
                device.Id,
                ex.Message);
        }
    }

    private async Task HandleRejectionAsync(
        HttpResponseMessage response,
        PushDeviceInfo device,
        Func<Guid, Task>? onUnregisteredDevice,
        bool throwOnFailure,
        CancellationToken cancellationToken)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.Gone)
        {
            logger.LogWarning("[APNs] Device {DeviceId} token is unregistered (410), marking for removal", device.Id);
            if (onUnregisteredDevice != null)
            {
                await onUnregisteredDevice(device.Id);
            }
            if (throwOnFailure)
                throw new PushDeviceUnregisteredException(
                    $"APNs reports device {device.Id} as unregistered; the device was removed.");
            return;
        }

        var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
        if (throwOnFailure)
            throw new InvalidOperationException(
                $"APNs refused the notification to device {device.Id} with HTTP {(int)response.StatusCode}: {errorContent}");
        logger.LogError(
            "[APNs] Failed to send push notification to device {DeviceId}. Status: {StatusCode}. Error: {ErrorContent}",
            device.Id,
            response.StatusCode,
            errorContent);
    }

    private string? GetOrGenerateToken(string p8Key, string keyId, string teamId)
    {
        var cacheKey = $"{teamId}_{keyId}";
        var now = DateTimeOffset.UtcNow;

        if (tokenCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > now)
        {
            return cached.Token;
        }

        try
        {
            var token = GenerateJwtToken(p8Key, keyId, teamId);
            var expiresAt = now.AddSeconds(TokenExpireSeconds);

            var cache = new ApnsTokenCache { Token = token, ExpiresAt = expiresAt };
            tokenCache.AddOrUpdate(cacheKey, cache, (_, _) => cache);

            return token;
        }
        catch (Exception ex)
        {
            logger.LogError("[APNs] Failed to generate JWT token: {Exception}", ex.Message);
            return null;
        }
    }

    internal static string GenerateJwtToken(string p8Key, string keyId, string teamId)
    {
        using var ecdsa = ECDsa.Create();
        var keyBytes = Convert.FromBase64String(p8Key.Replace("-----BEGIN PRIVATE KEY-----", "")
            .Replace("-----END PRIVATE KEY-----", "")
            .Replace("\n", "")
            .Trim());

        ecdsa.ImportPkcs8PrivateKey(keyBytes, out _);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var exp = now + TokenExpireSeconds;

        var header = new JsonObject { ["alg"] = "ES256", ["kid"] = keyId }.ToJsonString();
        var payload = new JsonObject { ["iss"] = teamId, ["iat"] = now, ["exp"] = exp }.ToJsonString();

        var headerEncoded = Base64UrlEncode(System.Text.Encoding.UTF8.GetBytes(header));
        var payloadEncoded = Base64UrlEncode(System.Text.Encoding.UTF8.GetBytes(payload));

        var signatureInput = $"{headerEncoded}.{payloadEncoded}";
        var signatureBytes = ecdsa.SignData(System.Text.Encoding.UTF8.GetBytes(signatureInput), HashAlgorithmName.SHA256);
        var signatureEncoded = Base64UrlEncode(signatureBytes);

        return $"{signatureInput}.{signatureEncoded}";
    }

    private static string Base64UrlEncode(byte[] data)
    {
        var base64 = Convert.ToBase64String(data);
        return base64.Replace("+", "-").Replace("/", "_").TrimEnd('=');
    }

    private sealed class ApnsTokenCache
    {
        public required string Token { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
    }

    [JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(ApnsPayload))]
    private sealed partial class ApnsJson : JsonSerializerContext;

    private sealed class ApnsPayload
    {
        [JsonPropertyName("aps")]
        public required ApnsAlert Aps { get; init; }
    }

    private sealed class ApnsAlert
    {
        [JsonPropertyName("alert")]
        public ApnsAlertContent? Alert { get; init; }

        [JsonPropertyName("badge")]
        public int? Badge { get; init; }

        [JsonPropertyName("sound")]
        public string? Sound { get; init; }
    }

    private sealed class ApnsAlertContent
    {
        [JsonPropertyName("title")]
        public required string Title { get; init; }

        [JsonPropertyName("body")]
        public required string Body { get; init; }
    }
}
