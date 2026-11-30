using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginAbstractions.Configuration;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Plugins.Ntfy.IntegrationTests;

public sealed class LiveNtfyE2ETests
{
    private static string? ServerUrl => Environment.GetEnvironmentVariable("NTFY_E2E_SERVER_URL");
    private static string? Topic => Environment.GetEnvironmentVariable("NTFY_E2E_TOPIC");
    private static string? Token => Environment.GetEnvironmentVariable("NTFY_E2E_TOKEN");

    [Fact]
    public async Task Every_path_delivers_to_the_live_topic()
    {
        Assert.SkipWhen(string.IsNullOrWhiteSpace(ServerUrl) || string.IsNullOrWhiteSpace(Topic),
            "Set NTFY_E2E_SERVER_URL, NTFY_E2E_TOPIC and, for a protected topic, NTFY_E2E_TOKEN.");

        var run = Guid.NewGuid().ToString("N")[..8];
        var since = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeSeconds().ToString();
        var config = new Dictionary<string, string>
        {
            [NtfySettings.ServerUrlKey] = ServerUrl!,
            [NtfySettings.TopicKey] = Topic!,
            [NtfySettings.AccessTokenKey] = Token ?? string.Empty,
        };

        (await SetupAsync(config)).Should().BeOfType<ConfigFlowResult.Finish>();

        var plugin = new NtfyPlugin(Guid.NewGuid(), config, new DirectEgress(), NullLogger.Instance);
        (await plugin.TestNotificationAsync($"[Reeve test {run}] sink", "Send test button: level warning.", "warning"))
            .Single().Success.Should().BeTrue();

        var blockOutputs = await PublishThroughBlockAsync(config, run);
        blockOutputs["Success"].Should().Be(true, (string?)blockOutputs["Error"]);

        await AlertAsync(plugin, run);

        var received = await NtfySubscriber.PollAsync(ServerUrl!, Topic!, Token, since);
        var titles = received.Select(m => m.TryGetProperty("title", out var t) ? t.GetString() : null).ToList();
        titles.Should().Contain(NtfyPluginFactory.ProbeTitle);
        titles.Should().Contain($"[Reeve test {run}] sink");
        titles.Should().Contain($"[Reeve test {run}] block");
        titles.Should().Contain($"reeve.test.{run}");
        received.Select(m => m.GetProperty("id").GetString()).Should().Contain((string?)blockOutputs["MessageId"]);
    }

    private static Task<ConfigFlowResult> SetupAsync(Dictionary<string, string> config)
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IHttpEgress>().Returns(new DirectEgress());
        var context = new ConfigFlowContext
        {
            FlowId = "live",
            UserId = Guid.NewGuid(),
            PluginTypeId = NtfyPluginFactory.TypeId,
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
            HostServices = host,
        };
        var answers = config.ToDictionary(kv => kv.Key, kv => (object?)kv.Value);
        return new NtfyPluginFactory().SubmitAsync(NtfyPluginFactory.FormStepId, answers, context, CancellationToken.None);
    }

    private static Task<IReadOnlyDictionary<string, object?>> PublishThroughBlockAsync(Dictionary<string, string> config, string run)
    {
        var settings = Substitute.For<ISettingsStoreAccess>();
        settings.WithSettingsStoreAsync(Arg.Any<Func<IIntegrationSettingsStore, CancellationToken, Task<IReadOnlyDictionary<string, string>>>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyDictionary<string, string>>(config));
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
        return new NtfyPublishBlock().ExecuteAsync(
            new Dictionary<string, object?>
            {
                ["InstanceId"] = Guid.NewGuid().ToString(),
                ["Title"] = $"[Reeve test {run}] block",
                ["Message"] = "Ntfy.Publish block: priority low, tags, click URL.",
                ["Priority"] = "low",
                ["Tags"] = "test_tube,house",
                ["ClickUrl"] = "https://ntfy.sh/docs/",
            },
            context,
            CancellationToken.None);
    }

    private static async Task AlertAsync(NtfyPlugin plugin, string run)
    {
        var locator = Substitute.For<IOutputPluginLocator>();
        locator.GetOutputPlugins().Returns([(Guid.NewGuid(), (IOutputPlugin)plugin)]);
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IOutputPluginLocator>().Returns(locator);
        host.TryGet<ISettingsStoreAccess>().Returns((ISettingsStoreAccess?)null);
        var subscriber = new NtfyAlertSubscriber(host, NullLogger<NtfyAlertSubscriber>.Instance);
        await subscriber.OnAlertRaisedAsync(
            new RepairsIssueRaisedEvent(Guid.NewGuid(), Guid.NewGuid(), $"reeve.test.{run}", "Warning",
                "System alert path: a Warning alert.", "Nothing to fix — this is a test.", null, DateTimeOffset.UtcNow),
            CancellationToken.None);
        await subscriber.WhenIdleAsync(TimeSpan.FromSeconds(15));
    }
}
