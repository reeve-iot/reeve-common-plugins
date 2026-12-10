using System.Net;
using System.Net.Http;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Plugins.DiscordWebhook;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Plugins.DiscordWebhook.Tests;

public sealed class DiscordWebhookPluginTests
{
    [Fact]
    public void PluginFactory_has_expected_metadata()
    {
        var factory = new DiscordWebhookPluginFactory();

        factory.PluginTypeId.Should().Be("discord-webhook");
        factory.Category.Should().Be(PluginCategory.Output);
        factory.StartStep.Should().NotBeNull("discord-webhook must opt in to config-flow");
    }

    [Fact]
    public void ConfigurationSchema_declares_the_webhook_url_as_sensitive_and_the_overrides_as_plain()
    {
        var schema = new DiscordWebhookPluginFactory().ConfigurationSchema;

        schema.Select(f => f.Name).Should().Equal("WebhookUrl", "DisplayName", "AvatarUrl");
        schema.Single(f => f.Name == "WebhookUrl").Sensitive.Should().BeTrue();
        schema.Where(f => f.Name != "WebhookUrl").Should().OnlyContain(f => !f.Sensitive);
    }

    [Fact]
    public void StartStep_is_InfoMessage_with_correct_id()
    {
        var factory = new DiscordWebhookPluginFactory();
        var step = factory.StartStep!;

        step.Mode.Should().Be(ConfigFlowStepMode.InfoMessage);
        step.Id.Should().Be("step-info");
        step.Title.Should().Contain("Discord");
    }

    [Fact]
    public async Task SubmitAsync_info_step_returns_form_step()
    {
        var factory = new DiscordWebhookPluginFactory();
        var context = MakeContext();

        var result = await factory.SubmitAsync("step-info", new Dictionary<string, object?>(), context, CancellationToken.None);

        var next = result.Should().BeOfType<ConfigFlowResult.NextStep>().Subject;
        next.Step.Mode.Should().Be(ConfigFlowStepMode.Form);
        next.Step.Id.Should().Be("step-form");
        next.Step.Fields.Should().NotBeNullOrEmpty();
        next.Step.Fields!.Should().Contain(f => f.Name == "WebhookUrl" && f.Sensitive);
    }

    [Theory]
    [InlineData(null, "Webhook URL is required")]
    [InlineData("", "Webhook URL is required")]
    [InlineData("not-a-url", "doesn't look like a Discord webhook URL")]
    [InlineData("https://evil.com/api/webhooks/123/abc", "doesn't look like a Discord webhook URL")]
    [InlineData("http://discord.com/api/webhooks/123/abc", "doesn't look like a Discord webhook URL")]
    public async Task SubmitAsync_form_step_retries_on_invalid_url(string? url, string expectedFragment)
    {
        var factory = new DiscordWebhookPluginFactory();
        var answers = new Dictionary<string, object?> { ["WebhookUrl"] = url };
        var context = MakeContext();

        var result = await factory.SubmitAsync("step-form", answers, context, CancellationToken.None);

        var retry = result.Should().BeOfType<ConfigFlowResult.Retry>().Subject;
        retry.Message.Should().Contain(expectedFragment);
    }

    [Theory]
    [InlineData("https://discord.com/api/webhooks/1234567890/abc-def_TOKEN")]
    [InlineData("https://ptb.discord.com/api/webhooks/9876543210/xyz-TOKEN123")]
    [InlineData("https://canary.discord.com/api/webhooks/111/aaa")]
    [InlineData("https://discord.com/api/webhooks/111/aaa?thread_id=123")]
    [InlineData("https://discord.com/api/v10/webhooks/111/aaa")]
    [InlineData("https://discord.com/api/webhooks/111/aaa/")]
    public async Task SubmitAsync_form_step_probes_a_valid_discord_url_with_a_get_and_finishes(string url)
    {
        var (factory, httpFactory, requests) = MakeFactoryWithHttpResponse(HttpStatusCode.OK);
        var answers = new Dictionary<string, object?> { ["WebhookUrl"] = url };

        var result = await factory.SubmitAsync("step-form", answers, MakeContext(httpFactory), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Finish>().Which.FinalConfig["WebhookUrl"].Should().Be(url);
        requests.Should().ContainSingle().Which.Method.Should().Be(HttpMethod.Get, "a POST probe would post to the channel");
    }

    [Fact]
    public async Task SubmitAsync_form_step_retries_on_invalid_avatar_url()
    {
        var (factory, httpFactory, requests) = MakeFactoryWithHttpResponse(HttpStatusCode.OK);
        var answers = new Dictionary<string, object?>
        {
            ["WebhookUrl"] = "https://discord.com/api/webhooks/123/abc",
            ["AvatarUrl"] = "not-a-valid-url",
        };

        var result = await factory.SubmitAsync("step-form", answers, MakeContext(httpFactory), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Retry>()
            .Which.Message.Should().Contain("Avatar URL");
        requests.Should().BeEmpty();
    }

    [Fact]
    public async Task SubmitAsync_form_step_finishes_with_every_field_so_an_edit_can_clear_the_avatar()
    {
        var (factory, httpFactory, _) = MakeFactoryWithHttpResponse(HttpStatusCode.OK);
        var answers = new Dictionary<string, object?>
        {
            ["WebhookUrl"] = "https://discord.com/api/webhooks/123/abc",
            ["DisplayName"] = "TestBot",
        };

        var result = await factory.SubmitAsync("step-form", answers, MakeContext(httpFactory), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Finish>().Which.FinalConfig.Should().BeEquivalentTo(
            new Dictionary<string, object?>
            {
                ["WebhookUrl"] = "https://discord.com/api/webhooks/123/abc",
                ["DisplayName"] = "TestBot",
                ["AvatarUrl"] = "",
            });
    }

    [Fact]
    public async Task A_webhook_Discord_rejects_keeps_the_operator_on_the_form_and_a_corrected_submit_finishes()
    {
        var status = HttpStatusCode.Unauthorized;
        var handler = new FakeDelegatingHandler(_ => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent("""{"message": "401: Unauthorized"}""", System.Text.Encoding.UTF8, "application/json"),
        }));
        var factory = new DiscordWebhookPluginFactory();
        var context = MakeContext(new FakeHttpClientFactory(handler));
        var answers = new Dictionary<string, object?> { ["WebhookUrl"] = "https://discord.com/api/webhooks/123/abc" };

        var refused = await factory.SubmitAsync("step-form", answers, context, CancellationToken.None);
        status = HttpStatusCode.OK;
        var corrected = await factory.SubmitAsync("step-form", answers, context, CancellationToken.None);

        refused.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Contain("401: Unauthorized");
        corrected.Should().BeOfType<ConfigFlowResult.Finish>();
    }

    [Fact]
    public async Task A_probe_that_times_out_asks_the_operator_to_try_again()
    {
        var handler = new FakeDelegatingHandler(_ => Task.FromException<HttpResponseMessage>(
            new TaskCanceledException("timed out", new TimeoutException())));
        var answers = new Dictionary<string, object?> { ["WebhookUrl"] = "https://discord.com/api/webhooks/123/abc" };

        var result = await new DiscordWebhookPluginFactory().SubmitAsync(
            "step-form", answers, MakeContext(new FakeHttpClientFactory(handler)), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Retry>();
    }

    [Fact]
    public async Task SubmitAsync_form_step_without_outbound_http_reports_the_missing_permission()
    {
        var answers = new Dictionary<string, object?> { ["WebhookUrl"] = "https://discord.com/api/webhooks/123/abc" };

        var result = await new DiscordWebhookPluginFactory().SubmitAsync(
            "step-form", answers, MakeContext(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("http.outbound");
    }

    [Fact]
    public async Task SubmitAsync_unknown_step_returns_error()
    {
        var factory = new DiscordWebhookPluginFactory();
        var context = MakeContext();

        var result = await factory.SubmitAsync("unknown-step", new Dictionary<string, object?>(), context, CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Error>()
            .Which.Message.Should().Contain("unknown-step");
    }

    [Fact]
    public void PluginRegistration_exposes_factory_and_workflow_block()
    {
        var registration = new DiscordWebhookPluginRegistration();

        var factories = registration.GetPluginFactories();
        factories.Should().ContainSingle(f => f.PluginTypeId == DiscordWebhookPluginFactory.TypeId);

        var blocks = registration.GetWorkflowBlockFactories();
        blocks.Should().ContainSingle(b => b.BlockTypeId == "Discord.SendMessage");
    }

    [Fact]
    public void DiscordSendMessageBlockFactory_has_required_ports()
    {
        var factory = new DiscordSendMessageBlockFactory();

        factory.BlockTypeId.Should().Be("Discord.SendMessage");
        factory.Inputs.Should().Contain(p => p.Name == "InstanceId" && p.IsRequired);
        factory.Inputs.Should().Contain(p => p.Name == "Content" && p.IsRequired);
        factory.Inputs.Should().Contain(p => p.Name == "EmbedTitle" && !p.IsRequired);
        factory.Inputs.Should().Contain(p => p.Name == "EmbedColor" && !p.IsRequired);
        factory.Outputs.Should().Contain(p => p.Name == "Success");
        factory.Outputs.Should().Contain(p => p.Name == "Error");
    }

    [Fact]
    public async Task Plugin_SendMessageAsync_returns_success_on_204()
    {
        var (plugin, _) = MakePluginWithHttpResponse(HttpStatusCode.NoContent,
            "https://discord.com/api/webhooks/123/abc");

        var (success, error) = await plugin.SendMessageAsync("Hello, Discord!");

        success.Should().BeTrue();
        error.Should().BeNull();
    }

    [Fact]
    public async Task Plugin_SendMessageAsync_returns_failure_on_401()
    {
        var (plugin, _) = MakePluginWithHttpResponse(HttpStatusCode.Unauthorized,
            "https://discord.com/api/webhooks/123/abc",
            """{"message":"401: Unauthorized"}""");

        var (success, error) = await plugin.SendMessageAsync("Hello?");

        success.Should().BeFalse();
        error.Should().Contain("401");
    }

    [Fact]
    public async Task Plugin_SendMessageAsync_uses_embed_when_title_provided()
    {
        HttpRequestMessage? capturedRequest = null;
        var handler = new FakeDelegatingHandler(req =>
        {
            capturedRequest = req;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        var factory = new FakeHttpClientFactory(handler);
        var plugin = new DiscordWebhookPlugin(
            Guid.NewGuid(),
            new Dictionary<string, string> { ["WebhookUrl"] = "https://discord.com/api/webhooks/123/abc" },
            factory,
            Substitute.For<ILogger>());

        await plugin.SendMessageAsync("embed body", embedTitle: "Alert Title", embedColor: 0xFF0000);

        capturedRequest.Should().NotBeNull();
        var body = await capturedRequest!.Content!.ReadAsStringAsync();
        body.Should().Contain("embeds");
        body.Should().Contain("Alert Title");
    }

    [Fact]
    public void Plugin_GetHealth_degraded_when_url_missing()
    {
        var plugin = new DiscordWebhookPlugin(
            Guid.NewGuid(),
            new Dictionary<string, string>(),
            Substitute.For<IHttpClientFactory>(),
            Substitute.For<ILogger>());

        var health = plugin.GetHealth();

        health.Status.Should().Be(PluginHealthStatus.Degraded);
    }

    [Fact]
    public void Plugin_GetHealth_healthy_when_url_present()
    {
        var plugin = new DiscordWebhookPlugin(
            Guid.NewGuid(),
            new Dictionary<string, string> { ["WebhookUrl"] = "https://discord.com/api/webhooks/123/abc" },
            Substitute.For<IHttpClientFactory>(),
            Substitute.For<ILogger>());

        var health = plugin.GetHealth();

        health.Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Theory]
    [InlineData("http://discord.com/api/webhooks/123/abc")]
    [InlineData("https://evil.test/api/webhooks/123/abc")]
    public void Plugin_GetHealth_reports_a_stored_url_that_is_not_a_discord_webhook(string url)
    {
        var plugin = new DiscordWebhookPlugin(
            Guid.NewGuid(),
            new Dictionary<string, string> { ["WebhookUrl"] = url },
            Substitute.For<IHttpClientFactory>(),
            Substitute.For<ILogger>());

        var health = plugin.GetHealth();

        health.Status.Should().Be(PluginHealthStatus.Degraded);
        health.Message.Should().Contain("not an https://discord.com/api/webhooks/");
    }

    [Fact]
    public void Block_factory_offers_an_optional_allow_mentions_input()
    {
        new DiscordSendMessageBlockFactory().Inputs
            .Should().Contain(p => p.Name == "AllowMentions" && !p.IsRequired && p.Type == PortValueType.Boolean);
    }

    private static ConfigFlowContext MakeContext(IHttpClientFactory? httpClientFactory = null)
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IHttpEgress>().Returns((IHttpEgress?)null);
        if (httpClientFactory is not null)
        {
            var egress = Substitute.For<IHttpEgress>();
            egress.CreateHttpClient(Arg.Any<PluginHttpClientOptions?>())
                .Returns(ci => httpClientFactory.CreateClient(string.Empty));
            host.TryGet<IHttpEgress>().Returns(egress);
        }
        return new ConfigFlowContext
        {
            FlowId = "test-flow-id",
            UserId = Guid.NewGuid(),
            PluginTypeId = DiscordWebhookPluginFactory.TypeId,
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
            HostServices = host,
        };
    }

    private static (DiscordWebhookPluginFactory Factory, FakeHttpClientFactory HttpFactory, List<HttpRequestMessage> Requests)
        MakeFactoryWithHttpResponse(HttpStatusCode statusCode)
    {
        var requests = new List<HttpRequestMessage>();
        var handler = new FakeDelegatingHandler(request =>
        {
            requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(statusCode));
        });

        return (new DiscordWebhookPluginFactory(), new FakeHttpClientFactory(handler), requests);
    }

    private static (DiscordWebhookPlugin Plugin, FakeHttpClientFactory HttpFactory)
        MakePluginWithHttpResponse(HttpStatusCode statusCode, string webhookUrl, string? body = null)
    {
        var response = new HttpResponseMessage(statusCode);
        if (body is not null)
            response.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");

        var handler = new FakeDelegatingHandler(_ => Task.FromResult(response));
        var httpFactory = new FakeHttpClientFactory(handler);

        var plugin = new DiscordWebhookPlugin(
            Guid.NewGuid(),
            new Dictionary<string, string> { ["WebhookUrl"] = webhookUrl },
            httpFactory,
            Substitute.For<ILogger>());

        return (plugin, httpFactory);
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FakeDelegatingHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }
}

public sealed class ProductionDiWorkflowBlockRegistrationTests
{
    [Fact]
    public void ProductionDi_Discord_SendMessage_block_is_reachable()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IWorkflowBlockRegistration>(
            new DiscordWebhookPluginRegistration());

        using var provider = services.BuildServiceProvider();

        var registrations = provider.GetRequiredService<IEnumerable<IWorkflowBlockRegistration>>();
        var allBlocks = registrations
            .SelectMany(r => r.GetWorkflowBlockFactories())
            .Select(f => f.BlockTypeId)
            .ToList();

        allBlocks.Should().Contain("Discord.SendMessage",
            "DiscordWebhookPluginRegistration must be wired as IWorkflowBlockRegistration in production DI");
    }
}
