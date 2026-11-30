using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;

namespace Reeve.Plugins.DiscordWebhook.Tests;

public sealed class DiscordAlertSubscriberTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private readonly FakeDiscord discord = new();
    private readonly RecordingClock clock = new();
    private readonly Dictionary<Guid, IReadOnlyDictionary<string, string>> configs = [];
    private readonly List<(Guid, IOutputPlugin)> running = [];

    private static RepairsIssueRaisedEvent Alert(
        string severity = "Error", string code = "bridge-unreachable", string message = "The bridge is unreachable.",
        string? fixHint = null, Guid? issueId = null) =>
        new(issueId ?? Guid.NewGuid(), Guid.NewGuid(), code, severity, message, fixHint, null, DateTimeOffset.UtcNow);

    private static Dictionary<string, string> Config(string webhookUrl) => new() { ["WebhookUrl"] = webhookUrl };

    private void Instance(string webhookUrl = "https://discord.com/api/webhooks/1/token")
    {
        var id = Guid.NewGuid();
        configs[id] = Config(webhookUrl);
        running.Add((id, new DiscordWebhookPlugin(id, configs[id], Substitute.For<IHttpClientFactory>(), NullLogger.Instance)));
    }

    private IPluginHostServices Host(ISettingsStoreAccess? settings, IHttpEgress? egress)
    {
        var host = Substitute.For<IPluginHostServices>();
        var locator = Substitute.For<IOutputPluginLocator>();
        locator.GetOutputPlugins().Returns(_ => running.ToList());
        host.TryGet<IOutputPluginLocator>().Returns(locator);
        host.TryGet<ISettingsStoreAccess>().Returns(settings);
        host.TryGet<IHttpEgress>().Returns(egress);
        host.TryGet<TimeProvider>().Returns(clock);
        return host;
    }

    private DiscordAlertSubscriber Subscriber() =>
        new(Host(new FakeSettings(configs), new FakeEgress(discord)), NullLogger<DiscordAlertSubscriber>.Instance);

    private static async Task Raise(DiscordAlertSubscriber subscriber, params RepairsIssueRaisedEvent[] alerts)
    {
        foreach (var alert in alerts)
            await subscriber.OnAlertRaisedAsync(alert, CancellationToken.None);
        await subscriber.WhenIdleAsync(Wait);
    }

    [Fact]
    public async Task An_alert_is_posted_as_an_embed_titled_by_its_code()
    {
        Instance();

        await Raise(Subscriber(), Alert());

        var embed = discord.Single.Embed;
        embed.GetProperty("title").GetString().Should().Be("bridge-unreachable");
        embed.GetProperty("description").GetString().Should().Be("The bridge is unreachable.");
    }

    [Fact]
    public async Task A_warning_looks_different_from_an_error_and_every_other_severity_looks_like_an_error()
    {
        Instance();

        await Raise(Subscriber(),
            Alert("Warning", code: "w"), Alert("Error", code: "e"), Alert("critical", code: "c"), Alert("SomethingNew", code: "n"));

        var colors = discord.Requests.ToDictionary(
            r => r.Embed.GetProperty("title").GetString()!, r => r.Embed.GetProperty("color").GetInt32());
        colors["w"].Should().NotBe(colors["e"]);
        colors["c"].Should().Be(colors["e"]);
        colors["n"].Should().Be(colors["e"], "an unrecognised severity is posted rather than dropped, as an error");
    }

    [Theory]
    [InlineData("Info")]
    [InlineData("info")]
    public async Task An_informational_alert_is_not_posted(string severity)
    {
        Instance();

        await Raise(Subscriber(), Alert(severity));

        discord.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task The_fix_hint_travels_with_the_message()
    {
        Instance();

        await Raise(Subscriber(), Alert(fixHint: "Check the bridge's power."));

        discord.Single.Embed.GetProperty("description").GetString()
            .Should().Be("The bridge is unreachable.\n\nCheck the bridge's power.");
    }

    [Fact]
    public async Task Every_Discord_instance_receives_the_alert_and_other_plugins_are_ignored()
    {
        Instance("https://discord.com/api/webhooks/1/a");
        Instance("https://discord.com/api/webhooks/2/b");
        running.Add((Guid.NewGuid(), Substitute.For<IOutputPlugin>()));

        await Raise(Subscriber(), Alert());

        discord.Requests.Select(r => r.Uri.AbsolutePath).Should().BeEquivalentTo("/api/webhooks/1/a", "/api/webhooks/2/b");
    }

    [Fact]
    public async Task An_instance_loaded_into_its_own_context_receives_the_alert()
    {
        var id = Guid.NewGuid();
        configs[id] = Config("https://discord.com/api/webhooks/7/own-context");
        running.Add((id, InstanceInOwnContext(id, configs[id])));

        await Raise(Subscriber(), Alert());

        discord.Single.Uri.AbsolutePath.Should().Be("/api/webhooks/7/own-context");
    }

    [Fact]
    public async Task Distinct_alerts_raised_together_are_all_posted()
    {
        Instance();

        await Raise(Subscriber(),
            Alert("Warning", code: "zigbee.device.offline"),
            Alert("Critical", code: "database.disk.full"),
            Alert("Error", code: "mqtt.broker.unreachable"));

        discord.Requests.Select(r => r.Embed.GetProperty("title").GetString())
            .Should().BeEquivalentTo("zigbee.device.offline", "database.disk.full", "mqtt.broker.unreachable");
    }

    [Fact]
    public async Task Every_change_of_an_issue_is_posted_so_one_that_returns_to_error_is_posted_again()
    {
        Instance();
        var issueId = Guid.NewGuid();

        await Raise(Subscriber(),
            Alert("Error", issueId: issueId), Alert("Warning", issueId: issueId), Alert("Error", issueId: issueId));

        discord.Requests.Should().HaveCount(3);
    }

    [Fact]
    public async Task An_instance_whose_config_cannot_be_read_does_not_stop_the_others()
    {
        Instance("https://discord.com/api/webhooks/1/a");
        running.Insert(0, (Guid.NewGuid(), running[0].Item2));

        await Raise(Subscriber(), Alert());

        discord.Single.Uri.AbsolutePath.Should().Be("/api/webhooks/1/a");
    }

    [Fact]
    public async Task An_instance_whose_post_throws_does_not_stop_the_others()
    {
        Instance("https://discord.com/api/webhooks/1/refused");
        Instance("https://discord.com/api/webhooks/2/b");
        discord.Answer(request => request.RequestUri!.AbsolutePath.EndsWith("/refused")
            ? throw new InvalidOperationException("egress refused")
            : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)));

        await Raise(Subscriber(), Alert(), Alert(code: "second"));

        discord.Requests.Where(r => r.Uri.AbsolutePath == "/api/webhooks/2/b").Should().HaveCount(2);
    }

    [Fact]
    public async Task An_alert_longer_than_Discord_accepts_is_cut_to_fit_rather_than_refused()
    {
        Instance();
        var hint = string.Concat(Enumerable.Repeat("🔌", 3000));

        await Raise(Subscriber(), Alert(code: new string('c', 400), fixHint: hint));

        var embed = discord.Single.Embed;
        embed.GetProperty("title").GetString()!.Length.Should().BeLessThanOrEqualTo(256);
        var description = embed.GetProperty("description").GetString()!;
        description.Length.Should().BeLessThanOrEqualTo(4096);
        description.Should().StartWith("The bridge is unreachable.").And.EndWith("…");
        char.IsHighSurrogate(description[^2]).Should().BeFalse("a cut emoji would be sent as a broken character");
    }

    [Fact]
    public async Task Without_the_permissions_to_read_and_post_nothing_is_posted_and_the_raise_still_succeeds()
    {
        Instance();
        var subscriber = new DiscordAlertSubscriber(Host(null, null), NullLogger<DiscordAlertSubscriber>.Instance);

        await Raise(subscriber, Alert());

        discord.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_burst_Discord_rate_limits_is_posted_after_the_waits_it_asks_for()
    {
        Instance();
        var limited = 3;
        discord.Answer(() => Task.FromResult(Interlocked.Decrement(ref limited) >= 0
            ? RateLimited(1.5)
            : new HttpResponseMessage(HttpStatusCode.NoContent)));

        await Raise(Subscriber(), Alert(code: "a"), Alert(code: "b"));

        discord.Requests.Select(r => r.Embed.GetProperty("title").GetString()).Should().Equal("a", "a", "a", "a", "b");
        clock.Waits.Should().Equal(Enumerable.Repeat(TimeSpan.FromSeconds(1.5), 3));
    }

    [Fact]
    public async Task A_rate_limit_longer_than_the_cap_fails_the_post_instead_of_stalling_the_queue()
    {
        Instance();
        discord.Answer(() => Task.FromResult(RateLimited(DiscordAlertSubscriber.MaxRateLimitWait.TotalSeconds + 1)));

        await Raise(Subscriber(), Alert());

        discord.Requests.Should().HaveCount(1);
        clock.Waits.Should().BeEmpty();
    }

    [Fact]
    public async Task Raising_returns_before_Discord_answers()
    {
        Instance();
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        discord.Answer(async () => { await answer.Task; return new HttpResponseMessage(HttpStatusCode.NoContent); });
        var subscriber = Subscriber();

        var raise = subscriber.OnAlertRaisedAsync(Alert(), CancellationToken.None);

        raise.IsCompleted.Should().BeTrue("the host awaits subscribers inside the issue registry's lock");
        answer.SetResult();
        await subscriber.WhenIdleAsync(Wait);
        discord.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_backlog_beyond_the_queue_is_dropped_without_blocking_the_raise()
    {
        Instance();
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        discord.Answer(async () => { await answer.Task; return new HttpResponseMessage(HttpStatusCode.NoContent); });
        var subscriber = Subscriber();

        var raises = Enumerable.Range(0, DiscordAlertSubscriber.QueueCapacity + 50)
            .Select(i => subscriber.OnAlertRaisedAsync(Alert(code: $"issue.{i}"), CancellationToken.None))
            .ToList();

        raises.Should().NotBeEmpty().And.OnlyContain(t => t.IsCompleted);
        answer.SetResult();
        await subscriber.WhenIdleAsync(Wait);
        discord.Requests.Count.Should().BeInRange(DiscordAlertSubscriber.QueueCapacity, DiscordAlertSubscriber.QueueCapacity + 1);
    }

    [Fact]
    public async Task Activates_with_only_what_the_grant_scoped_provider_vends()
    {
        Instance();
        var provider = new GrantScopedActivationProvider(Host(new FakeSettings(configs), new FakeEgress(discord)));

        var subscriber = (DiscordAlertSubscriber)ActivatorUtilities.CreateInstance(provider, typeof(DiscordAlertSubscriber));
        await Raise(subscriber, Alert());

        discord.Requests.Should().HaveCount(1);
    }

    private static HttpResponseMessage RateLimited(double seconds)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("""{"message":"You are being rate limited.","retry_after":999999,"global":false}""",
                System.Text.Encoding.UTF8, "application/json"),
        };
        response.Headers.Add("X-RateLimit-Reset-After", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return response;
    }

    private static IOutputPlugin InstanceInOwnContext(Guid id, IReadOnlyDictionary<string, string> config)
    {
        var path = typeof(DiscordWebhookPlugin).Assembly.Location;
        var type = new InstanceLoadContext(path).LoadFromAssemblyPath(path).GetType(typeof(DiscordWebhookPlugin).FullName!)!;
        type.Should().NotBeSameAs(typeof(DiscordWebhookPlugin), "the instance's type must not be the subscriber's");
        return (IOutputPlugin)Activator.CreateInstance(
            type, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [id, config, Substitute.For<IHttpClientFactory>(), NullLogger.Instance], null)!;
    }

    private sealed class InstanceLoadContext(string pluginPath) : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name) =>
            name.Name == Path.GetFileNameWithoutExtension(pluginPath) ? LoadFromAssemblyPath(pluginPath) : null;
    }

    private sealed class GrantScopedActivationProvider(IPluginHostServices host) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(IPluginHostServices) ? host
            : serviceType == typeof(ILoggerFactory) ? NullLoggerFactory.Instance
            : serviceType == typeof(ILogger<DiscordAlertSubscriber>) ? NullLogger<DiscordAlertSubscriber>.Instance
            : null;
    }

    private sealed class FakeDiscord : HttpMessageHandler
    {
        private Func<HttpRequestMessage, Task<HttpResponseMessage>> respond =
            _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));

        public ConcurrentQueue<Posted> Requests { get; } = new();

        public Posted Single => Requests.Should().ContainSingle().Subject;

        public void Answer(Func<Task<HttpResponseMessage>> responder) => respond = _ => responder();

        public void Answer(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) => respond = responder;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Enqueue(new Posted(request.RequestUri!, await request.Content!.ReadAsStringAsync(ct)));
            return await respond(request);
        }
    }

    private sealed record Posted(Uri Uri, string Body)
    {
        public JsonElement Embed => JsonDocument.Parse(Body).RootElement.GetProperty("embeds")[0];
    }

    private sealed class FakeEgress(HttpMessageHandler handler) : IHttpEgress
    {
        public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) => new(handler, disposeHandler: false);
    }

    private sealed class FakeSettings(IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, string>> siblings) : ISettingsStoreAccess
    {
        public Task WithSettingsStoreAsync(Func<IIntegrationSettingsStore, CancellationToken, Task> action, CancellationToken ct) =>
            action(new Store(siblings), ct);

        public Task<T> WithSettingsStoreAsync<T>(Func<IIntegrationSettingsStore, CancellationToken, Task<T>> action, CancellationToken ct) =>
            action(new Store(siblings), ct);

        private sealed class Store(IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, string>> siblings) : IIntegrationSettingsStore
        {
            public Task<IReadOnlyDictionary<string, string>> GetInstanceConfigAsync(Guid id, CancellationToken cancellationToken = default) =>
                siblings.TryGetValue(id, out var config)
                    ? Task.FromResult(config)
                    : throw new PluginPermissionDeniedException(PluginPermissions.Settings, "settings instance not owned by this plugin type");

            public Task SaveInstanceConfigAsync(Guid id, IReadOnlyDictionary<string, string> c, IEnumerable<string>? s, DateTimeOffset u, CancellationToken ct = default) => Task.CompletedTask;
            public Task DeleteInstanceConfigAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
            public Task SaveValueAsync<TValue>(string integrationKey, string settingKey, TValue value, DateTimeOffset u, CancellationToken ct) => Task.CompletedTask;
            public Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey, CancellationToken ct) => Task.FromResult<TValue?>(default);
        }
    }

    private sealed class RecordingClock : TimeProvider
    {
        public ConcurrentQueue<TimeSpan> Waits { get; } = new();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Waits.Enqueue(dueTime);
            return TimeProvider.System.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }
}
