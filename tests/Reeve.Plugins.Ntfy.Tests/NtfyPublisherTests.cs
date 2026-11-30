using System.Net;
using AwesomeAssertions;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Ntfy.Tests;

public sealed class NtfyPublisherTests
{
    private readonly FakeNtfyServer server = new();

    private static NtfySettings Settings(params (string, string)[] overrides)
    {
        NtfySettings.TryParse(Config.Valid(overrides), out var settings, out _).Should().BeTrue();
        return settings!;
    }

    private Task<NtfyPublishResult> Publish(NtfyMessage message, NtfySettings? settings = null, HttpClient? client = null) =>
        NtfyPublisher.PublishAsync(client ?? new HttpClient(server), settings ?? Settings(), message, CancellationToken.None);

    [Fact]
    public async Task Publishes_every_field_as_json_to_the_server_root_with_the_credential()
    {
        await Publish(new NtfyMessage("reeve_home", "Door open", "Café: water leak – ü", 5, ["warning", "door"], "https://reeve.test/x"));

        var request = server.Single;
        request.Method.Should().Be(HttpMethod.Post);
        request.Uri.Should().Be(new Uri("http://ntfy.test/"));
        request.Authorization.Should().Be($"Bearer {Config.Token}");
        request.Text("topic").Should().Be("reeve_home");
        request.Text("message").Should().Be("Door open");
        request.Text("title").Should().Be("Café: water leak – ü");
        request.Int("priority").Should().Be(5);
        request.Tags.Should().Equal("warning", "door");
        request.Text("click").Should().Be("https://reeve.test/x");
    }

    [Fact]
    public async Task Leaves_out_what_was_not_given_so_the_server_applies_its_defaults()
    {
        await Publish(new NtfyMessage("reeve_home", "hi", Tags: []));

        var request = server.Single;
        request.Has("title").Should().BeFalse();
        request.Has("priority").Should().BeFalse();
        request.Has("tags").Should().BeFalse();
        request.Has("click").Should().BeFalse();
    }

    [Fact]
    public async Task An_anonymous_instance_sends_no_authorization_header()
    {
        await Publish(new NtfyMessage("reeve_home", "hi"), Settings((NtfySettings.AccessTokenKey, "")));

        server.Single.Authorization.Should().BeNull();
    }

    [Fact]
    public async Task Returns_the_id_ntfy_assigned()
    {
        server.Answer(HttpStatusCode.OK, """{"id":"hKf3zX9qP1aB","time":1790000000,"event":"message","topic":"reeve_home"}""");

        var result = await Publish(new NtfyMessage("reeve_home", "hi"));

        result.Should().Be(NtfyPublishResult.Ok("hKf3zX9qP1aB"));
    }

    [Fact]
    public async Task A_refusal_reports_the_status_and_ntfys_reason_without_the_credential()
    {
        server.Answer(HttpStatusCode.Forbidden, """{"code":40301,"http":403,"error":"forbidden","link":"https://ntfy.sh/docs/publish/#authentication"}""");

        var result = await Publish(new NtfyMessage("reeve_home", "hi"));

        result.Success.Should().BeFalse();
        result.MessageId.Should().BeNull();
        result.Error.Should().Contain("403").And.Contain("forbidden").And.Contain("may not publish");
        result.Error.Should().NotContain(Config.Token);
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    public async Task A_redirect_is_reported_as_one_rather_than_as_a_bare_status(HttpStatusCode status)
    {
        server.Answer(status, "");

        var result = await Publish(new NtfyMessage("reeve_home", "hi"));

        result.Success.Should().BeFalse();
        result.Error.Should().Contain(((int)status).ToString()).And.Contain("redirected");
    }

    [Theory]
    [InlineData("zażółć gęślą jaźń 🚨 ")]
    [InlineData("\"quoted\" \\ ")]
    [InlineData("\u0001\u0002 ")]
    [InlineData("plain ascii ")]
    public async Task A_message_over_ntfys_limits_is_cut_on_a_character_boundary_and_marked(string unit)
    {
        var message = string.Concat(Enumerable.Repeat(unit, 8192 / unit.Length));

        await Publish(new NtfyMessage("reeve_home", message, Title: "Title", Tags: ["warning"]));

        var request = server.Single;
        var bodyBytes = System.Text.Encoding.UTF8.GetByteCount(request.Body!);
        var sent = request.Text("message")!;
        var messageBytes = System.Text.Encoding.UTF8.GetByteCount(sent);
        bodyBytes.Should().BeLessThan(8192);
        messageBytes.Should().BeLessThan(4096);
        (messageBytes >= 4092 || bodyBytes >= 8180).Should().BeTrue($"message {messageBytes} B, body {bodyBytes} B");
        sent.Should().EndWith("…");
        message.Should().StartWith(sent[..^1]);
    }

    [Fact]
    public async Task A_message_just_under_the_limit_is_sent_whole()
    {
        var message = new string('x', 4095);

        await Publish(new NtfyMessage("reeve_home", message, Title: "Title"));

        server.Single.Text("message").Should().Be(message);
    }

    [Fact]
    public async Task A_title_over_ntfys_limit_is_cut_rather_than_refused()
    {
        var title = string.Concat(Enumerable.Repeat("Café leak ü ", 200));

        await Publish(new NtfyMessage("reeve_home", "hi", Title: title));

        var sent = server.Single.Text("title")!;
        System.Text.Encoding.UTF8.GetByteCount(sent).Should().BeLessThanOrEqualTo(1024);
        sent.Should().EndWith("…");
        title.Should().StartWith(sent[..^1]);
    }

    [Fact]
    public async Task Non_ascii_text_travels_unescaped()
    {
        await Publish(new NtfyMessage("reeve_home", "Water leak – ü", Title: "Café"));

        server.Single.Body.Should().Contain("Water leak – ü").And.Contain("Café");
    }

    [Fact]
    public async Task A_proxy_error_page_still_reports_the_status()
    {
        server.Answer(HttpStatusCode.BadGateway, "<html>502 Bad Gateway</html>", "text/html");

        var result = await Publish(new NtfyMessage("reeve_home", "hi"));

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("502");
    }

    [Fact]
    public async Task An_unreachable_server_is_a_failed_result_not_an_exception()
    {
        server.Answer((_, _) => throw new HttpRequestException("Connection refused (ntfy.test:80)"));

        var result = await Publish(new NtfyMessage("reeve_home", "hi"));

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("Could not reach").And.Contain("Connection refused");
    }

    [Fact]
    public async Task A_host_outside_the_granted_allowlist_is_a_failed_result()
    {
        server.Answer((_, _) => throw new PluginEgressNotAllowedException("ntfy.test"));

        var result = await Publish(new NtfyMessage("reeve_home", "hi"));

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("ntfy.test");
    }

    [Fact]
    public async Task A_server_that_does_not_answer_in_time_is_a_failed_result()
    {
        server.Answer(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var client = new HttpClient(server) { Timeout = TimeSpan.FromMilliseconds(50) };

        var result = await Publish(new NtfyMessage("reeve_home", "hi"), client: client);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("did not answer");
    }

    [Fact]
    public async Task The_callers_own_cancellation_propagates()
    {
        using var cts = new CancellationTokenSource();
        server.Answer(async (_, ct) =>
        {
            await cts.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var act = () => NtfyPublisher.PublishAsync(new HttpClient(server), Settings(), new NtfyMessage("reeve_home", "hi"), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
