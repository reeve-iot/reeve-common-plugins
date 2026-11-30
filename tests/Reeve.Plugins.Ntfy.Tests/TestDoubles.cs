using System.Net;
using System.Text;
using AwesomeAssertions;
using System.Text.Json;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Ntfy.Tests;

internal sealed class FakeNtfyServer : HttpMessageHandler
{
    private Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond =
        (_, _) => Task.FromResult(Json(HttpStatusCode.OK, """{"id":"msg-1","event":"message"}"""));

    public List<RecordedRequest> Requests { get; } = [];

    public RecordedRequest Single => Requests.Should().ContainSingle().Subject;

    public FakeNtfyServer Answer(HttpStatusCode status, string body, string mediaType = "application/json")
    {
        respond = (_, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, mediaType),
        });
        return this;
    }

    public FakeNtfyServer Answer(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        respond = responder;
        return this;
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
        return await respond(request, cancellationToken);
    }
}

internal sealed record RecordedRequest(HttpMethod Method, Uri Uri, string? Authorization, string? Body)
{
    public JsonElement Json => JsonDocument.Parse(Body!).RootElement;

    public bool Has(string property) => Json.TryGetProperty(property, out _);

    public string? Text(string property) => Json.GetProperty(property).GetString();

    public int Int(string property) => Json.GetProperty(property).GetInt32();

    public string[] Tags => Json.GetProperty("tags").EnumerateArray().Select(t => t.GetString()!).ToArray();
}

internal sealed class FakeEgress(HttpMessageHandler handler) : IHttpEgress
{
    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null)
    {
        var client = new HttpClient(handler, disposeHandler: false);
        if (options?.Timeout is { } timeout) client.Timeout = timeout;
        return client;
    }
}

internal sealed class FakeSettings(IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, string>> siblings) : ISettingsStoreAccess
{
    public Exception? Failure { get; init; }

    private IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, string>> Siblings => siblings;

    public Task WithSettingsStoreAsync(Func<IIntegrationSettingsStore, CancellationToken, Task> action, CancellationToken ct) =>
        action(new Store(this), ct);

    public Task<T> WithSettingsStoreAsync<T>(Func<IIntegrationSettingsStore, CancellationToken, Task<T>> action, CancellationToken ct) =>
        action(new Store(this), ct);

    private sealed class Store(FakeSettings owner) : IIntegrationSettingsStore
    {
        public Task<IReadOnlyDictionary<string, string>> GetInstanceConfigAsync(Guid id, CancellationToken cancellationToken = default)
        {
            if (owner.Failure is not null)
                throw owner.Failure;
            return owner.Siblings.TryGetValue(id, out var config)
                ? Task.FromResult(config)
                : throw new PluginPermissionDeniedException(PluginPermissions.Settings, "settings instance not owned by this plugin type");
        }

        public Task SaveInstanceConfigAsync(Guid id, IReadOnlyDictionary<string, string> c, IEnumerable<string>? s, DateTimeOffset u, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteInstanceConfigAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public Task SaveValueAsync<TValue>(string integrationKey, string settingKey, TValue value, DateTimeOffset u, CancellationToken ct) => Task.CompletedTask;
        public Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey, CancellationToken ct) => Task.FromResult<TValue?>(default);
    }
}

internal static class Config
{
    public const string Token = "tk_supersecrettokenvalue000000001";

    public static Dictionary<string, string> Valid(params (string Key, string Value)[] overrides)
    {
        var config = new Dictionary<string, string>
        {
            [NtfySettings.ServerUrlKey] = "http://ntfy.test",
            [NtfySettings.TopicKey] = "reeve_home",
            [NtfySettings.AccessTokenKey] = Token,
        };
        foreach (var (key, value) in overrides)
            config[key] = value;
        return config;
    }
}
