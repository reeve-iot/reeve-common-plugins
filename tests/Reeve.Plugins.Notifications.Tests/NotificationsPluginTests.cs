using AwesomeAssertions;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Notifications;
using System.Net;

namespace Reeve.Plugins.Notifications.Tests;

public sealed class NotificationsPluginTests
{
    [Fact]
    public async Task Webhook_delivery_does_not_log_the_url()
    {
        const string url = "https://example.com/hook?token=secret-value";
        var logger = new CapturingLogger();
        var notifier = new WebhookNotifier(
            new TestHttpEgress(CreateHttpClientFactory(new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)))),
            logger);

        await notifier.SendAsync(url, "POST", "title", "message", "info", CancellationToken.None);

        logger.Entries.Select(e => e.Message).Should().NotContain(m => m.Contains(url) || m.Contains("secret-value"));
    }

    [Fact]
    public async Task Webhook_delivery_sets_its_own_request_timeout()
    {
        var egress = new OptionsCapturingHttpEgress(
            CreateHttpClientFactory(new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK))));
        var notifier = new WebhookNotifier(egress, new CapturingLogger());

        await notifier.SendAsync("https://example.com/hook", "POST", "title", "message", "info", CancellationToken.None, throwOnFailure: true);

        egress.LastOptions.Should().NotBeNull();
        egress.LastOptions!.Timeout.Should().Be(WebhookNotifier.RequestTimeout);
    }

    [Fact]
    public async Task Webhook_scheme_guard_does_not_log_the_url()
    {
        const string url = "ftp://example.com/hook?token=secret-value";
        var logger = new CapturingLogger();
        var notifier = new WebhookNotifier(
            new TestHttpEgress(CreateHttpClientFactory(new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)))),
            logger);

        await notifier.SendAsync(url, "POST", "title", "message", "info", CancellationToken.None);

        logger.Entries.Select(e => e.Message).Should().NotContain(m => m.Contains(url) || m.Contains("secret-value"));
        logger.Entries.Should().Contain(e => e.Message.Contains("URL scheme is not allowed"));
    }

    [Fact]
    public async Task SendNotificationAsync_throws_when_no_channel_is_configured()
    {
        var plugin = CreatePlugin(new Dictionary<string, string>(), new CapturingLogger());

        var act = () => plugin.SendNotificationAsync("Title", "Message");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("No notification channel is configured");
    }

    [Fact]
    public async Task SendNotificationAsync_throws_when_only_push_channels_are_configured_and_no_user_is_given()
    {
        var plugin = CreatePlugin(new Dictionary<string, string> { ["ApnsTeamId"] = "TEAM123456" }, new CapturingLogger());

        var act = () => plugin.SendNotificationAsync("Title", "Message");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("need a user");
    }

    [Fact]
    public async Task SendNotificationAsync_surfaces_cancellation()
    {
        var plugin = CreatePlugin(new Dictionary<string, string> { ["WebhookUrl"] = "https://example.com/webhook" }, new CapturingLogger());
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => plugin.SendNotificationAsync("Title", "Message", cancellationToken: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task SendNotificationAsync_dispatches_to_webhook_when_WebhookUrl_is_set()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var factory = CreateHttpClientFactory(handler);
        var logger = new CapturingLogger();
        var config = new Dictionary<string, string> { ["WebhookUrl"] = "https://example.com/webhook" };
        var hostServices = Substitute.For<IPluginHostServices>();

        var plugin = new NotificationsPlugin(
            Guid.NewGuid(),
            config,
            logger,
            new WebhookNotifier(new TestHttpEgress(factory), logger),
            new SmtpNotifier(logger),
            new FcmNotifier(new TestHttpEgress(factory), logger),
            new ApnsNotifier(new TestHttpEgress(factory), logger),
            hostServices);

        await plugin.SendNotificationAsync("Alert", "Something happened");

        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task SendNotificationAsync_fails_the_smtp_channel_when_SmtpTo_is_missing()
    {
        var config = new Dictionary<string, string> { ["SmtpHost"] = "smtp.example.com" };

        var act = () => CreatePlugin(config, new CapturingLogger()).SendNotificationAsync("Title", "Message");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("SMTP").And.Contain("'To' address is not configured");
    }

    [Fact]
    public async Task TestNotificationAsync_reports_webhook_failure_when_response_is_non_2xx()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var factory = CreateHttpClientFactory(handler);
        var logger = new CapturingLogger();
        var config = new Dictionary<string, string> { ["WebhookUrl"] = "https://example.com/webhook" };
        var hostServices = Substitute.For<IPluginHostServices>();

        var plugin = new NotificationsPlugin(
            Guid.NewGuid(),
            config,
            logger,
            new WebhookNotifier(new TestHttpEgress(factory), logger),
            new SmtpNotifier(logger),
            new FcmNotifier(new TestHttpEgress(factory), logger),
            new ApnsNotifier(new TestHttpEgress(factory), logger),
            hostServices);

        var results = await plugin.TestNotificationAsync("Alert", "Something happened");

        var webhook = results.Should().ContainSingle(r => r.ChannelName == "Webhook").Subject;
        webhook.Success.Should().BeFalse("a non-2xx webhook response is a failed delivery");
        webhook.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task TestNotificationAsync_reports_webhook_failure_when_url_is_guard_rejected()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var factory = CreateHttpClientFactory(handler);
        var logger = new CapturingLogger();
        var config = new Dictionary<string, string> { ["WebhookUrl"] = "ftp://example.com/webhook" };
        var hostServices = Substitute.For<IPluginHostServices>();

        var plugin = new NotificationsPlugin(
            Guid.NewGuid(),
            config,
            logger,
            new WebhookNotifier(new TestHttpEgress(factory), logger),
            new SmtpNotifier(logger),
            new FcmNotifier(new TestHttpEgress(factory), logger),
            new ApnsNotifier(new TestHttpEgress(factory), logger),
            hostServices);

        var results = await plugin.TestNotificationAsync("Alert", "Something happened");

        var webhook = results.Should().ContainSingle(r => r.ChannelName == "Webhook").Subject;
        webhook.Success.Should().BeFalse("a guard-rejected webhook URL is not a successful delivery");
        webhook.ErrorMessage.Should().NotBeNullOrEmpty();
        handler.CallCount.Should().Be(0, "the request must be rejected by the guard before any HTTP dispatch");
    }

    [Fact]
    public async Task TestNotificationAsync_reports_webhook_failure_when_method_is_guard_rejected()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var factory = CreateHttpClientFactory(handler);
        var logger = new CapturingLogger();
        var config = new Dictionary<string, string>
        {
            ["WebhookUrl"] = "https://example.com/webhook",
            ["WebhookMethod"] = "TRACE",
        };
        var hostServices = Substitute.For<IPluginHostServices>();

        var plugin = new NotificationsPlugin(
            Guid.NewGuid(),
            config,
            logger,
            new WebhookNotifier(new TestHttpEgress(factory), logger),
            new SmtpNotifier(logger),
            new FcmNotifier(new TestHttpEgress(factory), logger),
            new ApnsNotifier(new TestHttpEgress(factory), logger),
            hostServices);

        var results = await plugin.TestNotificationAsync("Alert", "Something happened");

        var webhook = results.Should().ContainSingle(r => r.ChannelName == "Webhook").Subject;
        webhook.Success.Should().BeFalse("a guard-rejected HTTP method is not a successful delivery");
        webhook.ErrorMessage.Should().NotBeNullOrEmpty();
        handler.CallCount.Should().Be(0, "the request must be rejected by the guard before any HTTP dispatch");
    }

    [Fact]
    public async Task SendNotificationAsync_throws_when_webhook_url_is_guard_rejected()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var factory = CreateHttpClientFactory(handler);
        var logger = new CapturingLogger();
        var config = new Dictionary<string, string> { ["WebhookUrl"] = "ftp://example.com/webhook" };
        var hostServices = Substitute.For<IPluginHostServices>();

        var plugin = new NotificationsPlugin(
            Guid.NewGuid(),
            config,
            logger,
            new WebhookNotifier(new TestHttpEgress(factory), logger),
            new SmtpNotifier(logger),
            new FcmNotifier(new TestHttpEgress(factory), logger),
            new ApnsNotifier(new TestHttpEgress(factory), logger),
            hostServices);

        var act = async () => await plugin.SendNotificationAsync("Alert", "Something happened");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Webhook").And.Contain("scheme");
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task TestNotificationAsync_reports_smtp_failure_when_client_throws()
    {
        var logger = new CapturingLogger();
        var smtpClient = Substitute.For<ISmtpClient>();
        smtpClient
            .ConnectAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<SecureSocketOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Connection refused"));
        var factory = Substitute.For<IHttpClientFactory>();
        var hostServices = Substitute.For<IPluginHostServices>();
        var config = new Dictionary<string, string>
        {
            ["SmtpHost"] = "smtp.example.com",
            ["SmtpTo"] = "to@example.com",
        };

        var plugin = new NotificationsPlugin(
            Guid.NewGuid(),
            config,
            logger,
            new WebhookNotifier(new TestHttpEgress(factory), logger),
            new SmtpNotifier(logger, () => smtpClient),
            new FcmNotifier(new TestHttpEgress(factory), logger),
            new ApnsNotifier(new TestHttpEgress(factory), logger),
            hostServices);

        var results = await plugin.TestNotificationAsync("Title", "Message");

        var smtp = results.Should().ContainSingle(r => r.ChannelName == "SMTP").Subject;
        smtp.Success.Should().BeFalse("a failed SMTP connection is a failed delivery");
        smtp.ErrorMessage.Should().Contain("Connection refused");
    }

    [Fact]
    public async Task SendNotificationAsync_throws_naming_the_webhook_when_it_fails()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var factory = CreateHttpClientFactory(handler);
        var logger = new CapturingLogger();
        var config = new Dictionary<string, string> { ["WebhookUrl"] = "https://example.com/webhook" };
        var hostServices = Substitute.For<IPluginHostServices>();

        var plugin = new NotificationsPlugin(
            Guid.NewGuid(),
            config,
            logger,
            new WebhookNotifier(new TestHttpEgress(factory), logger),
            new SmtpNotifier(logger),
            new FcmNotifier(new TestHttpEgress(factory), logger),
            new ApnsNotifier(new TestHttpEgress(factory), logger),
            hostServices);

        var act = async () => await plugin.SendNotificationAsync("Alert", "Something happened");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Webhook").And.Contain("500");
        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task SendNotificationAsync_tries_every_channel_and_names_only_the_one_that_failed()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var config = new Dictionary<string, string>
        {
            ["WebhookUrl"] = "https://example.com/webhook",
            ["SmtpHost"] = "smtp.example.com",
        };

        var act = () => CreatePlugin(config, handler).SendNotificationAsync("Alert", "Something happened");

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("SMTP").And.NotContain("Webhook");
        handler.CallCount.Should().Be(1, "the webhook is sent although the email channel fails");
    }

    [Fact]
    public async Task SendNotificationAsync_reports_a_timeout_as_a_failed_channel_not_as_cancellation()
    {
        var handler = new ThrowingHttpMessageHandler(new TaskCanceledException("The request timed out."));
        var config = new Dictionary<string, string> { ["WebhookUrl"] = "https://example.com/webhook" };

        var act = () => CreatePlugin(config, handler).SendNotificationAsync("Alert", "Something happened");

        (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should().Contain("Webhook").And.Contain("timed out");
    }

    private static NotificationsPlugin CreatePlugin(Dictionary<string, string> config, HttpMessageHandler handler)
    {
        var factory = CreateHttpClientFactory(handler);
        var logger = new CapturingLogger();
        return new NotificationsPlugin(
            Guid.NewGuid(),
            config,
            logger,
            new WebhookNotifier(new TestHttpEgress(factory), logger),
            new SmtpNotifier(logger),
            new FcmNotifier(new TestHttpEgress(factory), logger),
            new ApnsNotifier(new TestHttpEgress(factory), logger),
            Substitute.For<IPluginHostServices>());
    }

    private sealed class ThrowingHttpMessageHandler(Exception error) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(error);
    }

    private static NotificationsPlugin CreatePlugin(Dictionary<string, string> config, ILogger logger)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        var hostServices = Substitute.For<IPluginHostServices>();
        return new NotificationsPlugin(
            Guid.NewGuid(),
            config,
            logger,
            new WebhookNotifier(new TestHttpEgress(factory), logger),
            new SmtpNotifier(logger),
            new FcmNotifier(new TestHttpEgress(factory), logger),
            new ApnsNotifier(new TestHttpEgress(factory), logger),
            hostServices);
    }

    private static IHttpClientFactory CreateHttpClientFactory(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);
        return factory;
    }
}

public sealed class WebhookNotifierTests
{
    [Fact]
    public async Task SendAsync_logs_error_for_disallowed_method()
    {
        var logger = new CapturingLogger();
        var factory = Substitute.For<IHttpClientFactory>();
        var notifier = new WebhookNotifier(new TestHttpEgress(factory), logger);

        await notifier.SendAsync("https://example.com", "INVALID_METHOD", "Title", "Message", "info", CancellationToken.None);

        logger.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains("not allowed"));
        factory.DidNotReceive().CreateClient(Arg.Any<string>());
    }

    [Fact]
    public async Task SendAsync_logs_error_when_http_request_fails()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);
        var logger = new CapturingLogger();
        var notifier = new WebhookNotifier(new TestHttpEgress(factory), logger);

        await notifier.SendAsync("https://example.com", "POST", "Title", "Message", "info", CancellationToken.None);

        logger.Entries.Should().Contain(e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task SendAsync_succeeds_with_valid_method_and_ok_response()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);
        var logger = new CapturingLogger();
        var notifier = new WebhookNotifier(new TestHttpEgress(factory), logger);

        await notifier.SendAsync("https://example.com", "POST", "Title", "Message", "info", CancellationToken.None);

        handler.CallCount.Should().Be(1);
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task SendAsync_sends_lower_camel_case_json_payload()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);
        var logger = new CapturingLogger();
        var notifier = new WebhookNotifier(new TestHttpEgress(factory), logger);

        await notifier.SendAsync("https://example.com", "POST", "Title", "Message", "warning", CancellationToken.None);

        handler.LastRequestBody.Should().Contain("\"title\":\"Title\"");
        handler.LastRequestBody.Should().Contain("\"message\":\"Message\"");
        handler.LastRequestBody.Should().Contain("\"level\":\"warning\"");
        handler.LastRequestBody.Should().Contain("\"timestamp\":");
    }
}

public sealed class SmtpNotifierTests
{
    [Fact]
    public async Task SendAsync_logs_error_when_connection_throws()
    {
        var logger = new CapturingLogger();
        var smtpClient = Substitute.For<ISmtpClient>();
        smtpClient
            .ConnectAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<SecureSocketOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Connection refused"));
        var notifier = new SmtpNotifier(logger, () => smtpClient);

        await notifier.SendAsync(
            "smtp.example.com",
            587,
            SecureSocketOptions.Auto,
            null,
            null,
            "from@example.com",
            "to@example.com",
            "Title",
            "Message",
            CancellationToken.None);

        logger.Entries.Should().Contain(e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task SendAsync_authenticates_when_credentials_provided()
    {
        var logger = new CapturingLogger();
        var smtpClient = Substitute.For<ISmtpClient>();
        smtpClient.IsSecure.Returns(true);
        var notifier = new SmtpNotifier(logger, () => smtpClient);

        await notifier.SendAsync(
            "smtp.example.com",
            587,
            SecureSocketOptions.Auto,
            "user",
            "pass",
            "from@example.com",
            "to@example.com",
            "Title",
            "Message",
            CancellationToken.None);

        await smtpClient.Received(1).AuthenticateAsync("user", "pass", Arg.Any<CancellationToken>());
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task SendAsync_sends_the_composed_message()
    {
        var logger = new CapturingLogger();
        var smtpClient = Substitute.For<ISmtpClient>();
        var notifier = new SmtpNotifier(logger, () => smtpClient);

        await notifier.SendAsync(
            "smtp.example.com",
            587,
            SecureSocketOptions.Auto,
            null,
            null,
            "from@example.com",
            "to@example.com",
            "Title",
            "Message",
            CancellationToken.None);

        await smtpClient.Received(1).SendAsync(
            Arg.Is<ISendRequest>(request =>
                request.Message.Subject == "Title"
                && request.Message.TextBody == "Message"
                && request.Message.From.ToString() == "from@example.com"
                && request.Message.To.ToString() == "to@example.com"),
            Arg.Any<CancellationToken>());
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Error);
    }
}

public sealed class NotificationsPluginFactorySchemaTests
{
    private static readonly IReadOnlyCollection<PluginConfigField> Schema =
        new NotificationsPluginFactory().ConfigurationSchema;

    [Fact]
    public void ConfigurationSchema_marks_WebhookUrl_sensitive()
    {
        Schema.Single(f => f.Name == "WebhookUrl").Sensitive.Should().BeTrue();
    }

    [Fact]
    public void ConfigurationSchema_contains_ApnsP8Key_marked_Sensitive()
    {
        var field = Schema.SingleOrDefault(f => f.Name == "ApnsP8Key");
        field.Should().NotBeNull("APNs P8 private key must be declared in the schema so it gets masked on GET and encrypted at rest");
        field!.Sensitive.Should().BeTrue("ApnsP8Key is a secret EC private key and must be treated as sensitive");
    }

    [Fact]
    public void ConfigurationSchema_contains_ApnsKeyId_not_sensitive()
    {
        var field = Schema.SingleOrDefault(f => f.Name == "ApnsKeyId");
        field.Should().NotBeNull("ApnsKeyId must be declared in the schema");
        field!.Sensitive.Should().BeFalse();
    }

    [Fact]
    public void ConfigurationSchema_contains_ApnsTeamId_not_sensitive()
    {
        var field = Schema.SingleOrDefault(f => f.Name == "ApnsTeamId");
        field.Should().NotBeNull("ApnsTeamId must be declared in the schema");
        field!.Sensitive.Should().BeFalse();
    }

    [Fact]
    public void ConfigurationSchema_contains_ApnsBundleId_not_sensitive()
    {
        var field = Schema.SingleOrDefault(f => f.Name == "ApnsBundleId");
        field.Should().NotBeNull("ApnsBundleId must be declared in the schema");
        field!.Sensitive.Should().BeFalse();
    }

    [Fact]
    public void ConfigurationSchema_SmtpPassword_is_still_Sensitive()
    {
        var field = Schema.SingleOrDefault(f => f.Name == "SmtpPassword");
        field.Should().NotBeNull();
        field!.Sensitive.Should().BeTrue();
    }

    [Fact]
    public void ConfigurationSchema_FcmServiceAccountJson_is_still_Sensitive()
    {
        var field = Schema.SingleOrDefault(f => f.Name == "FcmServiceAccountJson");
        field.Should().NotBeNull();
        field!.Sensitive.Should().BeTrue();
    }
}

internal sealed class CapturingLogger : ILogger
{
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        Entries.Add((logLevel, formatter(state, exception)));
    }
}

internal sealed class OptionsCapturingHttpEgress(IHttpClientFactory factory) : IHttpEgress
{
    public PluginHttpClientOptions? LastOptions { get; private set; }

    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null)
    {
        LastOptions = options;
        return factory.CreateClient(string.Empty);
    }
}

internal sealed class FakeHttpMessageHandler(HttpResponseMessage response) : HttpMessageHandler
{
    public int CallCount { get; private set; }
    public string? LastRequestBody { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        CallCount++;
        LastRequestBody = request.Content is null
            ? null
            : await request.Content.ReadAsStringAsync(cancellationToken);
        return response;
    }
}
