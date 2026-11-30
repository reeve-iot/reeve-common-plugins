using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Ntfy.Tests;

public sealed class NtfyPluginTests
{
    private readonly FakeNtfyServer server = new();

    private NtfyPlugin Plugin(Dictionary<string, string>? config = null, bool withEgress = true) =>
        new(Guid.NewGuid(), config ?? Config.Valid(), withEgress ? new FakeEgress(server) : null, NullLogger.Instance);

    [Theory]
    [InlineData("info", 3, "information_source")]
    [InlineData("WARNING", 4, "warning")]
    [InlineData("error", 5, "rotating_light")]
    [InlineData("critical", 5, "rotating_light")]
    public async Task A_notification_is_published_at_the_priority_its_level_implies(string level, int priority, string tag)
    {
        await Plugin().SendNotificationAsync("Title", "Body", level);

        var request = server.Single;
        request.Text("topic").Should().Be("reeve_home");
        request.Text("title").Should().Be("Title");
        request.Text("message").Should().Be("Body");
        request.Int("priority").Should().Be(priority);
        request.Tags.Should().Equal(tag);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("success")]
    public async Task An_unknown_or_missing_level_is_published_at_the_default_priority_without_a_tag(string? level)
    {
        await Plugin().SendNotificationAsync("Title", "Body", level);

        server.Single.Int("priority").Should().Be(3);
        server.Single.Has("tags").Should().BeFalse();
    }

    [Fact]
    public async Task A_failed_delivery_throws_naming_the_channel_and_the_reason()
    {
        server.Answer(HttpStatusCode.InternalServerError, """{"error":"boom"}""");

        var act = () => Plugin().SendNotificationAsync("Title", "Body", "info");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("ntfy").And.Contain("500");
        server.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_misconfigured_instance_throws_on_send()
    {
        var act = () => Plugin(Config.Valid((NtfySettings.TopicKey, "bad topic"))).SendNotificationAsync("Title", "Body");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Topic");
        server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancelled_send_surfaces_as_cancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => Plugin().SendNotificationAsync("Title", "Body", cancellationToken: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task The_test_button_reports_success_on_the_ntfy_channel()
    {
        var results = await Plugin().TestNotificationAsync("Test", "Hello", "info", Guid.NewGuid());

        results.Should().Equal(new NotificationChannelResult("ntfy", true, null));
    }

    [Fact]
    public async Task The_test_button_reports_the_servers_refusal()
    {
        server.Answer(HttpStatusCode.Unauthorized, """{"code":40101,"http":401,"error":"unauthorized"}""");

        var results = await Plugin().TestNotificationAsync("Test", "Hello");

        var result = results.Should().ContainSingle().Subject;
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("401").And.Contain("rejected the credentials");
    }

    [Fact]
    public async Task A_misconfigured_instance_publishes_nothing_and_says_why()
    {
        var plugin = Plugin(Config.Valid((NtfySettings.TopicKey, "bad topic")));

        var results = await plugin.TestNotificationAsync("Test", "Hello");

        server.Requests.Should().BeEmpty();
        results.Single().ErrorMessage.Should().Contain("Topic");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.NotConfigured);
    }

    [Fact]
    public async Task Without_the_outbound_http_grant_the_instance_is_degraded_and_names_the_permission()
    {
        var plugin = Plugin(withEgress: false);

        var results = await plugin.TestNotificationAsync("Test", "Hello");

        results.Single().ErrorMessage.Should().Contain("http.outbound");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
    }

    [Fact]
    public async Task A_failed_delivery_degrades_the_instance_until_one_succeeds()
    {
        var plugin = Plugin();
        server.Answer(HttpStatusCode.Forbidden, """{"error":"forbidden"}""");

        await plugin.Invoking(p => p.SendNotificationAsync("Title", "Body")).Should().ThrowAsync<InvalidOperationException>();

        var degraded = plugin.GetHealth();
        degraded.Status.Should().Be(PluginHealthStatus.Degraded);
        degraded.Message.Should().Contain("403").And.NotContain(Config.Token);

        server.Answer(HttpStatusCode.OK, """{"id":"ok"}""");
        await plugin.SendNotificationAsync("Title", "Body");

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public void A_configured_instance_is_healthy_without_naming_its_topic()
    {
        var health = Plugin().GetHealth();

        health.Status.Should().Be(PluginHealthStatus.Healthy);
        health.Message.Should().NotContain("reeve_home");
    }

    [Fact]
    public void The_host_facing_constructor_takes_egress_and_logger_from_the_facade()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IHttpEgress>().Returns(new FakeEgress(server));
        host.Logger.Returns(NullLogger.Instance);

        var plugin = new NtfyPluginFactory().Create(Guid.NewGuid(), Config.Valid(), host);

        plugin.Should().BeOfType<NtfyPlugin>().Which.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }
}
