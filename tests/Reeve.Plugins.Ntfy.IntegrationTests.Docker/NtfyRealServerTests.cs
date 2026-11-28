using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Plugins.Ntfy.IntegrationTests;

public sealed class NtfyRealServerTests(NtfyServerFixture server) : IClassFixture<NtfyServerFixture>
{
    private static string NewTopic() => NtfyServerFixture.WritableTopicPrefix + Guid.NewGuid().ToString("N")[..12];

    private Dictionary<string, string> Config(string topic, params (string Key, string Value)[] overrides)
    {
        var config = new Dictionary<string, string>
        {
            [NtfySettings.ServerUrlKey] = server.ServerUrl,
            [NtfySettings.TopicKey] = topic,
            [NtfySettings.AccessTokenKey] = NtfyServerFixture.Token,
        };
        foreach (var (key, value) in overrides)
            config[key] = value;
        return config;
    }

    private static NtfyPlugin Plugin(Dictionary<string, string> config) =>
        new(Guid.NewGuid(), config, new DirectEgress(), NullLogger.Instance);

    [SkippableFact]
    public async Task A_notification_reaches_the_topic_as_a_subscriber_sees_it()
    {
        server.SkipIfUnavailable();
        var topic = NewTopic();

        var results = await Plugin(Config(topic)).TestNotificationAsync("Café: water leak – ü", "Water detected 💧", "error");

        results.Should().Equal(new NotificationChannelResult("ntfy", true, null));
        var message = (await server.PollAsync(topic)).Should().ContainSingle().Subject;
        message.GetProperty("title").GetString().Should().Be("Café: water leak – ü");
        message.GetProperty("message").GetString().Should().Be("Water detected 💧");
        message.GetProperty("priority").GetInt32().Should().Be(5);
        message.GetProperty("tags").EnumerateArray().Select(t => t.GetString()).Should().Equal("rotating_light");
    }

    [SkippableFact]
    public async Task The_block_returns_the_id_the_subscriber_sees()
    {
        server.SkipIfUnavailable();
        var topic = NewTopic();
        var instanceId = Guid.NewGuid();

        var settings = Substitute.For<ISettingsStoreAccess>();
        settings.WithSettingsStoreAsync(Arg.Any<Func<IIntegrationSettingsStore, CancellationToken, Task<IReadOnlyDictionary<string, string>>>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyDictionary<string, string>>(Config(topic)));
        var host = Substitute.For<IWorkflowHostServices>();
        host.TryGet<ISettingsStoreAccess>().Returns(settings);
        host.TryGet<IHttpEgress>().Returns(new DirectEgress());
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Logger = NullLogger.Instance,
            Services = Substitute.For<IServiceProvider>(),
            HostServices = host,
        };

        var outputs = await new NtfyPublishBlock().ExecuteAsync(
            new Dictionary<string, object?>
            {
                ["InstanceId"] = instanceId.ToString(),
                ["Message"] = "Garage door open",
                ["Priority"] = "high",
                ["Tags"] = "door,warning",
                ["ClickUrl"] = "https://reeve.test/garage",
            },
            context,
            CancellationToken.None);

        outputs["Success"].Should().Be(true, (string?)outputs["Error"]);
        var message = (await server.PollAsync(topic)).Should().ContainSingle().Subject;
        outputs["MessageId"].Should().Be(message.GetProperty("id").GetString());
        message.GetProperty("priority").GetInt32().Should().Be(4);
        message.GetProperty("click").GetString().Should().Be("https://reeve.test/garage");
        message.GetProperty("tags").EnumerateArray().Select(t => t.GetString()).Should().Equal("door", "warning");
    }

    [SkippableTheory]
    [InlineData("Café: water leak 💧 – ü ")]
    [InlineData("\"\u0001\u0002\" 🚨")]
    [InlineData("plain ascii ")]
    public async Task A_message_and_title_over_the_limits_arrive_as_cut_text(string unit)
    {
        server.SkipIfUnavailable();
        var topic = NewTopic();
        var body = string.Concat(Enumerable.Repeat(unit, 9000 / unit.Length));
        var title = string.Concat(Enumerable.Repeat("Long alert ü ", 150));

        var results = await Plugin(Config(topic)).TestNotificationAsync(title, body, "warning");

        results.Single().Success.Should().BeTrue(results.Single().ErrorMessage);
        var message = (await server.PollAsync(topic)).Should().ContainSingle().Subject;
        message.TryGetProperty("attachment", out _).Should().BeFalse();
        var text = message.GetProperty("message").GetString()!;
        text.Should().EndWith("…");
        body.Should().StartWith(text[..^1]);
        title.Should().StartWith(message.GetProperty("title").GetString()![..^1]);
    }

    [SkippableFact]
    public async Task A_topic_the_credential_may_only_read_is_refused_with_403()
    {
        server.SkipIfUnavailable();

        var results = await Plugin(Config(NtfyServerFixture.ReadOnlyTopic)).TestNotificationAsync("t", "m");

        results.Single().Success.Should().BeFalse();
        results.Single().ErrorMessage.Should().Contain("403").And.NotContain(NtfyServerFixture.Token);
    }

    [SkippableFact]
    public async Task A_wrong_token_is_refused_with_401()
    {
        server.SkipIfUnavailable();

        var results = await Plugin(Config(NewTopic(), (NtfySettings.AccessTokenKey, "tk_wrongwrongwrongwrongwrongwrong0"))).TestNotificationAsync("t", "m");

        results.Single().ErrorMessage.Should().Contain("401");
    }

    [SkippableFact]
    public async Task A_username_and_password_publish_too()
    {
        server.SkipIfUnavailable();
        var topic = NewTopic();
        var config = Config(topic,
            (NtfySettings.AccessTokenKey, ""),
            (NtfySettings.UsernameKey, NtfyServerFixture.Username),
            (NtfySettings.PasswordKey, NtfyServerFixture.Password));

        var results = await Plugin(config).TestNotificationAsync("t", "via basic auth");

        results.Single().Success.Should().BeTrue();
        (await server.PollAsync(topic)).Single().GetProperty("message").GetString().Should().Be("via basic auth");
    }

    [SkippableFact]
    public async Task Setup_publishes_one_quiet_probe_and_finishes()
    {
        server.SkipIfUnavailable();
        var topic = NewTopic();
        var answers = Config(topic).ToDictionary(kv => kv.Key, kv => (object?)kv.Value);
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IHttpEgress>().Returns(new DirectEgress());
        var context = new ConfigFlowContext
        {
            FlowId = "flow",
            UserId = Guid.NewGuid(),
            PluginTypeId = NtfyPluginFactory.TypeId,
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
            HostServices = host,
        };

        var result = await new NtfyPluginFactory().SubmitAsync(NtfyPluginFactory.FormStepId, answers, context, CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Finish>();
        var probe = (await server.PollAsync(topic)).Should().ContainSingle().Subject;
        probe.GetProperty("priority").GetInt32().Should().Be(1);
    }
}
