using System.Buffers.Text;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Mime;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.PluginAbstractions;
using Reeve.Plugins.LgThinQ.Devices;

namespace Reeve.Plugins.LgThinQ.Api;

internal sealed record ThinQListedDevice(string Id, string Type, string? Model, string Name);

internal sealed record ThinQPushCertificate(string CertificatePem, string Topic);

internal sealed class ThinQApi(HttpClient http, LgThinQConfig config, string clientId)
{
    private const string ServicePhase = "OP";
    private const string ServiceCode = "SVC202";
    private const string DevicePath = "devices/{deviceId}";
    private const int MaxCodeLength = 8;

    public Func<Uri, bool> IsPushServer { get; init; } = ThinQRegions.IsPushServer;

    public async Task<IReadOnlyList<ThinQListedDevice>> GetDevicesAsync(CancellationToken ct)
    {
        var answer = await SendAsync(HttpMethod.Get, "devices", null, null, ct).ConfigureAwait(false);
        if (answer is not JsonArray list)
        {
            throw Unreadable("device list");
        }

        return [.. list.OfType<JsonObject>().Select(ReadDevice).OfType<ThinQListedDevice>()];
    }

    public async Task<JsonObject> GetProfileAsync(string deviceId, CancellationToken ct) =>
        await SendAsync(HttpMethod.Get, DevicePath + "/profile", deviceId, null, ct).ConfigureAwait(false) as JsonObject
        ?? throw Unreadable("appliance profile");

    public async Task<JsonNode> GetStateAsync(string deviceId, CancellationToken ct) =>
        await SendAsync(HttpMethod.Get, DevicePath + "/state", deviceId, null, ct).ConfigureAwait(false)
        ?? throw Unreadable("appliance state");

    public async Task<bool> OffersEnergyUsageAsync(string deviceId, CancellationToken ct)
    {
        var answer = await SendAsync(HttpMethod.Get, "devices/energy/{deviceId}/profile", deviceId, null, ct).ConfigureAwait(false);
        return answer.Child("result")?["property"] is JsonArray offered && offered.Any(name => name.Text() == ThinQEnergy.Property);
    }

    public async Task<double?> GetEnergyUsageAsync(string deviceId, bool monthly, DateOnly date, CancellationToken ct)
    {
        var (period, day) = monthly ? ("MONTHLY", date.ToString("yyyyMM", CultureInfo.InvariantCulture)) : ("DAILY", date.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        var answer = await SendAsync(HttpMethod.Get, "devices/energy/{deviceId}/usage", deviceId, null, ct,
            $"?property={ThinQEnergy.Property}&period={period}&startDate={day}&endDate={day}").ConfigureAwait(false);
        return ThinQEnergy.Sum(answer.Child("result"));
    }

    public Task ControlAsync(string deviceId, JsonObject payload, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, DevicePath + "/control", deviceId, payload, ct);

    public async Task SubscribeAsync(string deviceId, CancellationToken ct)
    {
        try
        {
            await SendAsync(HttpMethod.Post, "push/{deviceId}/subscribe", deviceId, null, ct).ConfigureAwait(false);
        }
        catch (ThinQApiException ex) when (ex.Code == ThinQErrors.AlreadySubscribed)
        {
        }

        await RenewEventsAsync(deviceId, ct).ConfigureAwait(false);
    }

    public Task RenewEventsAsync(string deviceId, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "event/{deviceId}/subscribe", deviceId,
            new JsonObject { ["expire"] = new JsonObject { ["unit"] = "HOUR", ["timer"] = ThinQAppliance.SubscriptionHours } }, ct);

    public async Task<Uri> GetPushServerAsync(CancellationToken ct)
    {
        var answer = await SendAsync(HttpMethod.Get, "route", null, null, ct).ConfigureAwait(false);
        if (!Uri.TryCreate((answer as JsonObject)?["mqttServer"].Text(), UriKind.Absolute, out var server) || server.Scheme != "mqtts")
        {
            throw Unreadable("push server address");
        }

        return IsPushServer(server)
            ? server
            : throw new InvalidDataException(
                $"LG names the push server {server.Host}, which is neither AWS IoT nor lgthinq.com, so the plugin does not connect to it. Update the plugin.");
    }

    public async Task<ThinQPushCertificate> IssueCertificateAsync(string signingRequest, CancellationToken ct)
    {
        await SendAsync(HttpMethod.Post, "client", null, PushClient(), ct).ConfigureAwait(false);

        var answer = await SendAsync(HttpMethod.Post, "client/certificate", null,
            new JsonObject { ["service-code"] = ServiceCode, ["csr"] = signingRequest }, ct).ConfigureAwait(false);
        var result = answer.Child("result");
        return result?["certificatePem"].Text() is { } pem && (result["subscriptions"] as JsonArray)?.FirstOrDefault().Text() is { } topic
            ? new ThinQPushCertificate(pem, topic)
            : throw Unreadable("push certificate");
    }

    public Task DeregisterAsync(CancellationToken ct) => SendAsync(HttpMethod.Delete, "client", null, PushClient(), ct);

    private static JsonObject PushClient() => new()
    {
        ["type"] = "MQTT",
        ["service-code"] = ServiceCode,
        ["device-type"] = "607",
        ["allowExist"] = true,
    };

    private async Task<JsonNode?> SendAsync(
        HttpMethod method, string template, string? deviceId, JsonObject? body, CancellationToken ct, string query = "")
    {
        var path = template.Replace("{deviceId}", Uri.EscapeDataString(deviceId ?? string.Empty), StringComparison.Ordinal);
        using var request = new HttpRequestMessage(method, $"https://{config.ApiHost}/{path}{query}");
        request.Options.Set(PluginHttpRequestOptions.PathTemplate, "/" + template);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.AccessToken);
        request.Headers.Add("x-country", config.Country);
        request.Headers.Add("x-message-id", Base64Url.EncodeToString(Guid.NewGuid().ToByteArray()));
        request.Headers.Add("x-client-id", clientId);
        request.Headers.Add("x-api-key", config.ApiKey);
        request.Headers.Add("x-service-phase", ServicePhase);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, MediaTypeNames.Application.Json);
            if (template.EndsWith("/control", StringComparison.Ordinal))
            {
                request.Headers.Add("x-conditional-control", "true");
            }
        }

        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        var answer = Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (response.IsSuccessStatusCode)
        {
            return answer is null ? throw Unreadable("answer") : answer["response"];
        }

        throw ThinQErrors.From(ErrorCode(answer), (int)response.StatusCode);
    }

    private static string? ErrorCode(JsonObject? answer) =>
        answer.Child("error")?["code"].Text() is { Length: > 0 and <= MaxCodeLength } code && code.All(char.IsAsciiLetterOrDigit)
            ? code
            : null;

    private static JsonObject? Parse(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ThinQListedDevice? ReadDevice(JsonObject entry)
    {
        var info = entry.Child("deviceInfo");
        return entry["deviceId"].Text() is { Length: > 0 } id && info?["deviceType"].Text() is { Length: > 0 } type
            ? new ThinQListedDevice(id, type, info["modelName"].Text(), info["alias"].Text() is { Length: > 0 } alias ? alias : $"LG {info["modelName"].Text() ?? type}")
            : null;
    }

    private static InvalidDataException Unreadable(string what) => new($"LG's {what} could not be read.");
}
