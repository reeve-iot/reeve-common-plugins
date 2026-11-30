using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;

namespace Reeve.Plugins.Ntfy.Tests;

public sealed class NtfyAlertSubscriberTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private readonly FakeNtfyServer server = new();
    private readonly Dictionary<Guid, IReadOnlyDictionary<string, string>> configs = [];
    private readonly List<(Guid, IOutputPlugin)> running = [];

    private static RepairsIssueRaisedEvent Alert(string severity = "Error", string? fixHint = null, Guid? issueId = null) =>
        new(issueId ?? Guid.NewGuid(), Guid.NewGuid(), "mqtt.broker.unreachable", severity, "The MQTT broker is unreachable.",
            fixHint, null, DateTimeOffset.UtcNow);

    private NtfyPlugin Instance(params (string, string)[] overrides)
    {
        var id = Guid.NewGuid();
        var config = Config.Valid(overrides);
        var plugin = new NtfyPlugin(id, config, new FakeEgress(server), NullLogger.Instance);
        configs[id] = config;
        running.Add((id, plugin));
        return plugin;
    }

    private IPluginHostServices Host(ISettingsStoreAccess? settings)
    {
        var host = Substitute.For<IPluginHostServices>();
        var locator = Substitute.For<IOutputPluginLocator>();
        locator.GetOutputPlugins().Returns(_ => running.ToList());
        host.TryGet<IOutputPluginLocator>().Returns(locator);
        host.TryGet<ISettingsStoreAccess>().Returns(settings);
        return host;
    }

    private NtfyAlertSubscriber Subscriber(ISettingsStoreAccess? settings = null) =>
        new(Host(settings ?? new FakeSettings(configs)), NullLogger<NtfyAlertSubscriber>.Instance);

    private static async Task Raise(NtfyAlertSubscriber subscriber, params RepairsIssueRaisedEvent[] alerts)
    {
        foreach (var alert in alerts)
            await subscriber.OnAlertRaisedAsync(alert, CancellationToken.None);
        await subscriber.WhenIdleAsync(Wait);
    }

    [Theory]
    [InlineData("Warning", 4, "warning")]
    [InlineData("Error", 5, "rotating_light")]
    [InlineData("critical", 5, "rotating_light")]
    [InlineData("SomethingNew", 4, "warning")]
    public async Task An_alert_is_published_at_the_priority_its_severity_implies(string severity, int priority, string tag)
    {
        Instance();

        await Raise(Subscriber(), Alert(severity));

        var request = server.Single;
        request.Text("title").Should().Be("mqtt.broker.unreachable");
        request.Text("message").Should().Be("The MQTT broker is unreachable.");
        request.Int("priority").Should().Be(priority);
        request.Tags.Should().Equal(tag);
    }

    [Theory]
    [InlineData("Info")]
    [InlineData("info")]
    public async Task An_informational_alert_is_not_published(string severity)
    {
        Instance();

        await Raise(Subscriber(), Alert(severity));

        server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task The_fix_hint_travels_with_the_message()
    {
        Instance();

        await Raise(Subscriber(), Alert(fixHint: "Check the broker pod."));

        server.Single.Text("message").Should().Be("The MQTT broker is unreachable.\n\nCheck the broker pod.");
    }

    [Fact]
    public async Task Only_instances_whose_stored_config_forwards_alerts_receive_them()
    {
        Instance((NtfySettings.TopicKey, "alerts"));
        Instance((NtfySettings.TopicKey, "quiet"), (NtfySettings.ForwardSystemAlertsKey, "False"));
        running.Add((Guid.NewGuid(), Substitute.For<INotificationSink>()));

        await Raise(Subscriber(), Alert());

        server.Single.Text("topic").Should().Be("alerts");
    }

    [Fact]
    public async Task Every_change_the_registry_delivers_is_published_even_back_to_an_earlier_state()
    {
        Instance();
        var issueId = Guid.NewGuid();

        await Raise(Subscriber(), Alert("Error", issueId: issueId), Alert("Warning", issueId: issueId), Alert("Error", issueId: issueId));

        server.Requests.Select(r => r.Int("priority")).Should().Equal(5, 4, 5);
    }

    [Fact]
    public async Task An_instance_in_its_own_load_context_receives_alerts()
    {
        var isolated = InstanceInOwnContext(Config.Valid((NtfySettings.TopicKey, "isolated")));
        isolated.Plugin.GetType().Should().NotBe(typeof(NtfyPlugin), "the test needs a genuinely foreign type");
        running.Add(isolated);
        configs[isolated.Id] = Config.Valid((NtfySettings.TopicKey, "isolated"));

        await Raise(Subscriber(), Alert());

        server.Single.Text("topic").Should().Be("isolated");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_config_that_cannot_be_read_forwards_rather_than_losing_the_alert(bool facadeMissing)
    {
        Instance((NtfySettings.ForwardSystemAlertsKey, "False"));
        var subscriber = facadeMissing
            ? new NtfyAlertSubscriber(Host(null), NullLogger<NtfyAlertSubscriber>.Instance)
            : Subscriber(new FakeSettings(configs) { Failure = new InvalidOperationException("db down") });

        await Raise(subscriber, Alert());

        server.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_failed_delivery_marks_the_instance_degraded()
    {
        var plugin = Instance();
        server.Answer(HttpStatusCode.Forbidden, """{"error":"forbidden"}""");

        await Raise(Subscriber(), Alert());

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
    }

    [Fact]
    public async Task A_failing_instance_does_not_keep_the_alert_from_the_next_one()
    {
        Instance((NtfySettings.TopicKey, "first"));
        Instance((NtfySettings.TopicKey, "second"));
        var calls = 0;
        server.Answer((_, _) => Task.FromResult(Interlocked.Increment(ref calls) == 1
            ? FakeNtfyServer.Json(HttpStatusCode.InternalServerError, """{"error":"boom"}""")
            : FakeNtfyServer.Json(HttpStatusCode.OK, """{"id":"ok"}""")));

        await Raise(Subscriber(), Alert());

        server.Requests.Select(r => r.Text("topic")).Should().Equal("first", "second");
    }

    [Fact]
    public async Task Raising_returns_before_ntfy_answers()
    {
        Instance();
        var answer = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Answer((_, _) => answer.Task);
        var subscriber = Subscriber();

        var raise = Task.Run(() => subscriber.OnAlertRaisedAsync(Alert(), CancellationToken.None));

        (await Task.WhenAny(raise, Task.Delay(Wait))).Should().BeSameAs(raise, "the host awaits subscribers inside the issue registry's lock");
        answer.SetResult(FakeNtfyServer.Json(HttpStatusCode.OK, """{"id":"x"}"""));
        await subscriber.WhenIdleAsync(Wait);
        server.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_backlog_beyond_the_queue_is_dropped_without_blocking_the_raise()
    {
        Instance();
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Answer(async (_, _) => { await answer.Task; return FakeNtfyServer.Json(HttpStatusCode.OK, "{}"); });
        var subscriber = Subscriber();

        var raises = Task.Run(async () =>
        {
            foreach (var _ in Enumerable.Range(0, NtfyAlertSubscriber.QueueCapacity + 50))
                await subscriber.OnAlertRaisedAsync(Alert(), CancellationToken.None);
        });

        (await Task.WhenAny(raises, Task.Delay(Wait))).Should().BeSameAs(raises);
        answer.SetResult();
        await subscriber.WhenIdleAsync(Wait);
        server.Requests.Count.Should().BeInRange(NtfyAlertSubscriber.QueueCapacity, NtfyAlertSubscriber.QueueCapacity + 1);
    }

    [Fact]
    public async Task Activates_with_only_what_the_grant_scoped_provider_vends()
    {
        Instance();
        var provider = new GrantScopedActivationProvider(Host(new FakeSettings(configs)));

        var subscriber = (NtfyAlertSubscriber)ActivatorUtilities.CreateInstance(provider, typeof(NtfyAlertSubscriber));
        await Raise(subscriber, Alert());

        server.Requests.Should().HaveCount(1);
    }

    private (Guid Id, IOutputPlugin Plugin) InstanceInOwnContext(IReadOnlyDictionary<string, string> config)
    {
        var context = new InstanceLoadContext(typeof(NtfyPlugin).Assembly.Location);
        var assembly = context.LoadFromAssemblyPath(typeof(NtfyPlugin).Assembly.Location);
        var type = assembly.GetType(typeof(NtfyPlugin).FullName!)!;
        var id = Guid.NewGuid();
        var plugin = Activator.CreateInstance(
            type, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [id, config, new FakeEgress(server), NullLogger.Instance], null)!;
        return (id, (IOutputPlugin)plugin);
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
            : serviceType == typeof(ILogger<NtfyAlertSubscriber>) ? NullLogger<NtfyAlertSubscriber>.Instance
            : null;
    }
}
