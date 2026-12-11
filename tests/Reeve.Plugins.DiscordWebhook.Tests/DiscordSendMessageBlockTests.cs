using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Plugins.DiscordWebhook.Tests;

public sealed class DiscordSendMessageBlockTests
{
    private const string WebhookUrl = "https://discord.com/api/webhooks/999/test-token";

    [Fact]
    public async Task Sends_plain_text_to_the_configured_webhook_via_the_facade()
    {
        var instanceId = Guid.NewGuid();
        var handler = new CapturingHandler();
        var (context, _) = MakeContext(
            instanceId,
            config: new Dictionary<string, string> { ["WebhookUrl"] = WebhookUrl, ["DisplayName"] = "FacadeBot" },
            handler: handler);

        var result = await new DiscordSendMessageBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["InstanceId"] = instanceId.ToString(), ["Content"] = "Hello via facade!" },
            context,
            CancellationToken.None);

        result["Success"].Should().Be(true);

        handler.LastRequest.Should().NotBeNull("the block must POST to Discord via the http.outbound facade");
        handler.LastRequest!.Method.Should().Be(HttpMethod.Post);
        handler.LastRequest.RequestUri!.ToString().Should().Be(WebhookUrl,
            "delivery must hit the CONFIGURED webhook URL read through the settings facade");
        handler.LastBody.Should().Contain("Hello via facade!");
        handler.LastBody.Should().Contain("FacadeBot");
    }

    [Fact]
    public async Task Refuses_a_stored_url_that_is_not_a_discord_webhook()
    {
        var instanceId = Guid.NewGuid();
        var handler = new CapturingHandler();
        var (context, _) = MakeContext(
            instanceId,
            config: new Dictionary<string, string> { ["WebhookUrl"] = "http://discord.com/api/webhooks/999/test-token" },
            handler: handler);

        var result = await new DiscordSendMessageBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["InstanceId"] = instanceId.ToString(), ["Content"] = "Hello" },
            context,
            CancellationToken.None);

        result["Success"].Should().Be(false);
        ((string?)result["Error"]).Should().Contain("nothing was posted");
        handler.LastRequest.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-guid")]
    public async Task Refuses_an_instance_id_that_is_not_a_guid(string instanceId)
    {
        var handler = new CapturingHandler();
        var (context, _) = MakeContext(
            Guid.NewGuid(),
            config: new Dictionary<string, string> { ["WebhookUrl"] = WebhookUrl },
            handler: handler);

        var result = await new DiscordSendMessageBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["InstanceId"] = instanceId, ["Content"] = "Hello" },
            context,
            CancellationToken.None);

        result["Success"].Should().Be(false);
        ((string?)result["Error"]).Should().Contain("InstanceId");
        handler.LastRequest.Should().BeNull();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Mentions_are_suppressed_unless_the_author_allows_them(bool? allowMentions, bool suppressed)
    {
        var instanceId = Guid.NewGuid();
        var handler = new CapturingHandler();
        var (context, _) = MakeContext(
            instanceId,
            config: new Dictionary<string, string> { ["WebhookUrl"] = WebhookUrl },
            handler: handler);
        var inputs = new Dictionary<string, object?> { ["InstanceId"] = instanceId.ToString(), ["Content"] = "@here dinner" };
        if (allowMentions is not null)
            inputs["AllowMentions"] = allowMentions.Value;

        var result = await new DiscordSendMessageBlock().ExecuteAsync(inputs, context, CancellationToken.None);

        result["Success"].Should().Be(true);
        if (suppressed)
            handler.LastBody.Should().Contain(@"""allowed_mentions"":{""parse"":[]}");
        else
            handler.LastBody.Should().NotContain("allowed_mentions");
    }

    [Fact]
    public async Task AllowMentions_that_is_not_a_boolean_is_refused_before_posting()
    {
        var instanceId = Guid.NewGuid();
        var handler = new CapturingHandler();
        var (context, _) = MakeContext(
            instanceId,
            config: new Dictionary<string, string> { ["WebhookUrl"] = WebhookUrl },
            handler: handler);

        var result = await new DiscordSendMessageBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["InstanceId"] = instanceId.ToString(), ["Content"] = "x", ["AllowMentions"] = "yes" },
            context,
            CancellationToken.None);

        result["Success"].Should().Be(false);
        ((string?)result["Error"]).Should().Contain("AllowMentions");
        handler.LastRequest.Should().BeNull();
    }

    [Fact]
    public async Task Sends_embed_when_title_provided_via_the_facade()
    {
        var instanceId = Guid.NewGuid();
        var handler = new CapturingHandler();
        var (context, _) = MakeContext(
            instanceId,
            config: new Dictionary<string, string> { ["WebhookUrl"] = WebhookUrl },
            handler: handler);

        var result = await new DiscordSendMessageBlock().ExecuteAsync(
            new Dictionary<string, object?>
            {
                ["InstanceId"] = instanceId.ToString(),
                ["Content"] = "Alert body",
                ["EmbedTitle"] = "Alert Title",
                ["EmbedColor"] = 16711680.0,
            },
            context,
            CancellationToken.None);

        result["Success"].Should().Be(true);
        handler.LastBody.Should().Contain("embeds");
        handler.LastBody.Should().Contain("Alert Title");
        handler.LastBody.Should().Contain("Alert body");
    }

    [Theory]
    [InlineData("Content", 5L)]
    [InlineData("EmbedTitle", true)]
    [InlineData("EmbedColor", "16711680")]
    [InlineData("EmbedColor", 1.5)]
    [InlineData("EmbedColor", 16777216.0)]
    public async Task A_value_off_its_port_type_fails_the_block_without_sending(string input, object value)
    {
        var instanceId = Guid.NewGuid();
        var handler = new CapturingHandler();
        var (context, _) = MakeContext(
            instanceId,
            config: new Dictionary<string, string> { ["WebhookUrl"] = WebhookUrl },
            handler: handler);

        var result = await new DiscordSendMessageBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["InstanceId"] = instanceId.ToString(), ["Content"] = "x", [input] = value },
            context,
            CancellationToken.None);

        result["Success"].Should().Be(false);
        handler.LastBody.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Every_output_is_a_value_of_its_declared_port_on_success_and_on_failure(bool configured)
    {
        var instanceId = Guid.NewGuid();
        var config = configured ? new Dictionary<string, string> { ["WebhookUrl"] = WebhookUrl } : new Dictionary<string, string>();
        var (context, _) = MakeContext(instanceId, config, new CapturingHandler());

        var result = await new DiscordSendMessageBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["InstanceId"] = instanceId.ToString(), ["Content"] = "x" },
            context,
            CancellationToken.None);

        result["Success"].Should().Be(configured);
        var outputs = new DiscordSendMessageBlockFactory().Outputs;
        result.Keys.Should().BeEquivalentTo(outputs.Select(p => p.Name));
        foreach (var port in outputs)
            result[port.Name].Should().BeOfType(ClrTypeOf(port.Type), $"output '{port.Name}' is declared {port.Type.Name}");
    }

    [Fact]
    public async Task A_refused_egress_is_reported_on_the_error_output()
    {
        var instanceId = Guid.NewGuid();
        var (context, _) = MakeContext(
            instanceId, new Dictionary<string, string> { ["WebhookUrl"] = WebhookUrl }, new EgressRefusingHandler());

        var result = await new DiscordSendMessageBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["InstanceId"] = instanceId.ToString(), ["Content"] = "x" },
            context,
            CancellationToken.None);

        result["Success"].Should().Be(false);
        ((string?)result["Error"]).Should().Contain("discord.com");
    }

    private static Type ClrTypeOf(PortValueType type) =>
        type == PortValueType.String ? typeof(string)
        : type == PortValueType.Boolean ? typeof(bool)
        : throw new NotSupportedException(type.Name);

    [Fact]
    public async Task Reports_failure_when_instance_has_no_webhook_url()
    {
        var instanceId = Guid.NewGuid();
        var handler = new CapturingHandler();
        var (context, _) = MakeContext(instanceId, config: new Dictionary<string, string>(), handler: handler);

        var result = await new DiscordSendMessageBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["InstanceId"] = instanceId.ToString(), ["Content"] = "x" },
            context,
            CancellationToken.None);

        result["Success"].Should().Be(false);
        ((string?)result["Error"]).Should().Contain("WebhookUrl");
        handler.LastRequest.Should().BeNull("no egress when the config is incomplete");
    }

    [Fact]
    public async Task Fails_gracefully_when_http_outbound_capability_is_not_granted()
    {
        var instanceId = Guid.NewGuid();
        var host = new FakeHost(
            settings: new FakeSettings(instanceId, new Dictionary<string, string> { ["WebhookUrl"] = WebhookUrl }),
            egress: null);

        var context = MakeContextFor(host);

        var result = await new DiscordSendMessageBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["InstanceId"] = instanceId.ToString(), ["Content"] = "x" },
            context,
            CancellationToken.None);

        result["Success"].Should().Be(false);
        ((string?)result["Error"]).Should().Contain("http.outbound");
    }

    [Fact]
    public async Task Fails_gracefully_when_settings_capability_is_not_granted()
    {
        var instanceId = Guid.NewGuid();
        var host = new FakeHost(settings: null, egress: null);

        var context = MakeContextFor(host);

        var result = await new DiscordSendMessageBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["InstanceId"] = instanceId.ToString(), ["Content"] = "x" },
            context,
            CancellationToken.None);

        result["Success"].Should().Be(false);
        ((string?)result["Error"]).Should().Contain("settings");
    }

    [Fact]
    public async Task Never_touches_the_deny_all_block_services_provider()
    {
        var instanceId = Guid.NewGuid();
        var handler = new CapturingHandler();
        var (context, _) = MakeContext(
            instanceId,
            config: new Dictionary<string, string> { ["WebhookUrl"] = WebhookUrl },
            handler: handler,
            services: new ThrowingServiceProvider());

        var result = await new DiscordSendMessageBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["InstanceId"] = instanceId.ToString(), ["Content"] = "x" },
            context,
            CancellationToken.None);

        result["Success"].Should().Be(true);
    }

    [Theory]
    [InlineData("plain", null, null, null)]
    [InlineData("plain-avatar", "https://cdn.test/a.png", null, null)]
    [InlineData("embed", null, "Alert", null)]
    [InlineData("embed-color", null, "Alert", 65280.0)]
    [InlineData("embed-avatar", "https://cdn.test/a.png", "Alert", null)]
    [InlineData("embed-avatar-color", "https://cdn.test/a.png", "Alert", 65280.0)]
    [InlineData("embed-color-zero", null, "Alert", 0.0)]
    public async Task Block_sends_the_golden_bytes(
        string shape, string? avatarUrl, string? embedTitle, double? embedColor)
    {
        var instanceId = Guid.NewGuid();
        var handler = new CapturingHandler();
        var config = new Dictionary<string, string> { ["WebhookUrl"] = WebhookUrl, ["DisplayName"] = "Bot" };
        if (avatarUrl is not null) config["AvatarUrl"] = avatarUrl;
        var (context, _) = MakeContext(instanceId, config, handler);
        var inputs = new Dictionary<string, object?> { ["InstanceId"] = instanceId.ToString(), ["Content"] = "hé \"<b>\" & ok" };
        if (embedTitle is not null) inputs["EmbedTitle"] = embedTitle;
        if (embedColor is not null) inputs["EmbedColor"] = embedColor;

        var result = await new DiscordSendMessageBlock().ExecuteAsync(inputs, context, CancellationToken.None);

        result["Success"].Should().Be(true);
        handler.LastBody.Should().Be(BlockGolden[shape]);
        handler.LastRequest!.Content!.Headers.ContentType!.ToString().Should().Be("application/json; charset=utf-8");
    }

    [Fact]
    public async Task Block_sends_Reeve_and_a_null_avatar_url_for_an_empty_display_name_and_avatar_url()
    {
        var instanceId = Guid.NewGuid();
        var handler = new CapturingHandler();
        var config = new Dictionary<string, string> { ["WebhookUrl"] = WebhookUrl, ["DisplayName"] = "", ["AvatarUrl"] = "" };
        var (context, _) = MakeContext(instanceId, config, handler);
        var inputs = new Dictionary<string, object?> { ["InstanceId"] = instanceId.ToString(), ["Content"] = "hé \"<b>\" & ok" };

        var result = await new DiscordSendMessageBlock().ExecuteAsync(inputs, context, CancellationToken.None);

        result["Success"].Should().Be(true);
        handler.LastBody.Should().Be(@"{""username"":""Reeve"",""avatar_url"":null,""content"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok"",""allowed_mentions"":{""parse"":[]}}");
    }

    private static readonly IReadOnlyDictionary<string, string> BlockGolden = new Dictionary<string, string>
    {
        ["plain"] = @"{""username"":""Bot"",""avatar_url"":null,""content"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok"",""allowed_mentions"":{""parse"":[]}}",
        ["plain-avatar"] = @"{""username"":""Bot"",""avatar_url"":""https://cdn.test/a.png"",""content"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok"",""allowed_mentions"":{""parse"":[]}}",
        ["embed"] = @"{""username"":""Bot"",""avatar_url"":null,""embeds"":[{""title"":""Alert"",""description"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok""}],""allowed_mentions"":{""parse"":[]}}",
        ["embed-color"] = @"{""username"":""Bot"",""avatar_url"":null,""embeds"":[{""title"":""Alert"",""description"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok"",""color"":65280}],""allowed_mentions"":{""parse"":[]}}",
        ["embed-avatar"] = @"{""username"":""Bot"",""avatar_url"":""https://cdn.test/a.png"",""embeds"":[{""title"":""Alert"",""description"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok""}],""allowed_mentions"":{""parse"":[]}}",
        ["embed-color-zero"] = @"{""username"":""Bot"",""avatar_url"":null,""embeds"":[{""title"":""Alert"",""description"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok"",""color"":0}],""allowed_mentions"":{""parse"":[]}}",
        ["embed-avatar-color"] = @"{""username"":""Bot"",""avatar_url"":""https://cdn.test/a.png"",""embeds"":[{""title"":""Alert"",""description"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok"",""color"":65280}],""allowed_mentions"":{""parse"":[]}}",
    };

    private static (WorkflowBlockContext Context, FakeHost Host) MakeContext(
        Guid instanceId,
        IReadOnlyDictionary<string, string> config,
        HttpMessageHandler handler,
        IServiceProvider? services = null)
    {
        var host = new FakeHost(
            settings: new FakeSettings(instanceId, config),
            egress: new FakeEgress(handler));

        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Logger = NullLogger.Instance,
            Services = services ?? new ThrowingServiceProvider(),
            HostServices = host,
        };
        return (context, host);
    }

    private static WorkflowBlockContext MakeContextFor(IWorkflowHostServices host) => new()
    {
        ExecutionId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Logger = NullLogger.Instance,
        Services = new ThrowingServiceProvider(),
        HostServices = host,
    };

    private sealed class FakeHost(ISettingsStoreAccess? settings, IHttpEgress? egress) : IWorkflowHostServices
    {
        public IReadOnlyCollection<string> GrantedPermissions { get; } =
            new[] { PluginPermissions.Settings, PluginPermissions.HttpOutbound };

        public T? TryGet<T>() where T : class
        {
            if (typeof(T) == typeof(ISettingsStoreAccess)) return (T?)settings;
            if (typeof(T) == typeof(IHttpEgress)) return (T?)egress;
            return null;
        }
    }

    private sealed class FakeSettings(Guid instanceId, IReadOnlyDictionary<string, string> config) : ISettingsStoreAccess
    {
        private readonly IIntegrationSettingsStore store = new FakeSettingsStore(instanceId, config);

        public Task WithSettingsStoreAsync(Func<IIntegrationSettingsStore, CancellationToken, Task> action, CancellationToken ct)
            => action(store, ct);

        public Task<T> WithSettingsStoreAsync<T>(Func<IIntegrationSettingsStore, CancellationToken, Task<T>> action, CancellationToken ct)
            => action(store, ct);
    }

    private sealed class FakeSettingsStore(Guid instanceId, IReadOnlyDictionary<string, string> config) : IIntegrationSettingsStore
    {
        public Task<IReadOnlyDictionary<string, string>> GetInstanceConfigAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult(id == instanceId ? config : new Dictionary<string, string>());
        public Task SaveInstanceConfigAsync(Guid id, IReadOnlyDictionary<string, string> c, IEnumerable<string>? s, DateTimeOffset u, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteInstanceConfigAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public Task SaveValueAsync<TValue>(string integrationKey, string settingKey, TValue value, DateTimeOffset u, CancellationToken ct) => Task.CompletedTask;
        public Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey, CancellationToken ct) => Task.FromResult<TValue?>(default);
    }

    private sealed class FakeEgress(HttpMessageHandler handler) : IHttpEgress
    {
        public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) => new(handler, disposeHandler: false);
    }

    private sealed class ThrowingServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            throw new InvalidOperationException(
                $"Plugin block reached the deny-all Services provider for '{serviceType}'. " +
                "It must use the grant-scoped HostServices facade instead.");
    }

    private sealed class EgressRefusingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new PluginEgressNotAllowedException(request.RequestUri!.Host);
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            if (request.Content is not null)
                LastBody = await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.NoContent) { RequestMessage = request };
        }
    }
}
