using AwesomeAssertions;
using MailKit.Net.Smtp;
using MailKit.Security;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Notifications;

namespace Reeve.Plugins.Notifications.Tests;

public sealed class SmtpSecurityTests
{
    [Fact]
    public async Task The_prefilled_form_connects_with_automatic_security()
    {
        var schema = new NotificationsPluginFactory().ConfigurationSchema;
        var config = schema
            .Where(f => f.DefaultValue is not null)
            .ToDictionary(f => f.Name, f => f.DefaultValue!);
        config["SmtpHost"] = "smtp.example.com";
        config["SmtpTo"] = "to@example.com";
        var smtp = Substitute.For<ISmtpClient>();

        var results = await CreatePlugin(config, smtp).TestNotificationAsync("Title", "Message");

        results.Should().ContainSingle(r => r.ChannelName == "SMTP").Which.Success.Should().BeTrue();
        await smtp.Received(1).ConnectAsync("smtp.example.com", 587, SecureSocketOptions.Auto, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Every_security_mode_the_form_offers_reaches_the_connection_as_chosen()
    {
        var field = new NotificationsPluginFactory().ConfigurationSchema.Single(f => f.Name == "SmtpSecurity");
        field.Options.Should().NotBeNullOrEmpty();

        foreach (var option in field.Options!)
        {
            var smtp = Substitute.For<ISmtpClient>();
            var config = SmtpConfig();
            config["SmtpSecurity"] = option.Value;

            var results = await CreatePlugin(config, smtp).TestNotificationAsync("Title", "Message");

            results.Should().ContainSingle(r => r.ChannelName == "SMTP").Which.Success.Should().BeTrue(option.Value);
            await smtp.Received(1).ConnectAsync(
                Arg.Any<string>(), Arg.Any<int>(), Enum.Parse<SecureSocketOptions>(option.Value), Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task An_unknown_security_mode_is_refused_before_connecting()
    {
        var smtp = Substitute.For<ISmtpClient>();
        var config = SmtpConfig();
        config["SmtpSecurity"] = "true";

        var results = await CreatePlugin(config, smtp).TestNotificationAsync("Title", "Message");

        var result = results.Should().ContainSingle(r => r.ChannelName == "SMTP").Subject;
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("'true'");
        await smtp.DidNotReceiveWithAnyArgs().ConnectAsync(default!, default, default(SecureSocketOptions), default);
    }

    [Fact]
    public async Task An_unknown_security_mode_is_reported_in_health_and_on_the_send_path()
    {
        var smtp = Substitute.For<ISmtpClient>();
        var logger = new CapturingLogger();
        var config = SmtpConfig();
        config["SmtpSecurity"] = "true";
        var plugin = CreatePlugin(config, smtp, logger);

        var health = plugin.GetHealth();
        var send = () => plugin.SendNotificationAsync("Title", "Message");

        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().Contain("'true'");
        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("SMTP").And.Contain("'true'");
        await smtp.DidNotReceiveWithAnyArgs().ConnectAsync(default!, default, default(SecureSocketOptions), default);
    }

    [Fact]
    public void A_valid_configuration_is_healthy()
    {
        CreatePlugin(SmtpConfig(), Substitute.For<ISmtpClient>()).GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task Automatic_security_does_not_send_the_password_over_a_plaintext_connection()
    {
        var smtp = Substitute.For<ISmtpClient>();
        smtp.IsSecure.Returns(false);

        var results = await CreatePlugin(SmtpConfigWithLogin(), smtp).TestNotificationAsync("Title", "Message");

        var result = results.Should().ContainSingle(r => r.ChannelName == "SMTP").Subject;
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("did not offer TLS");
        await smtp.DidNotReceiveWithAnyArgs().AuthenticateAsync(default(string)!, default(string)!, default);
        await smtp.DidNotReceiveWithAnyArgs().SendAsync(default(MailKit.SendRequest)!, default);
    }

    [Fact]
    public async Task Automatic_security_logs_in_once_the_connection_is_encrypted()
    {
        var smtp = Substitute.For<ISmtpClient>();
        smtp.IsSecure.Returns(true);

        var results = await CreatePlugin(SmtpConfigWithLogin(), smtp).TestNotificationAsync("Title", "Message");

        results.Should().ContainSingle(r => r.ChannelName == "SMTP").Which.Success.Should().BeTrue();
        await smtp.Received(1).AuthenticateAsync("user", "secret", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Security_none_still_logs_in_over_plaintext_when_chosen_explicitly()
    {
        var smtp = Substitute.For<ISmtpClient>();
        smtp.IsSecure.Returns(false);
        var config = SmtpConfigWithLogin();
        config["SmtpSecurity"] = "None";

        var results = await CreatePlugin(config, smtp).TestNotificationAsync("Title", "Message");

        results.Should().ContainSingle(r => r.ChannelName == "SMTP").Which.Success.Should().BeTrue();
        await smtp.Received(1).AuthenticateAsync("user", "secret", Arg.Any<CancellationToken>());
    }

    private static Dictionary<string, string> SmtpConfigWithLogin()
    {
        var config = SmtpConfig();
        config["SmtpUsername"] = "user";
        config["SmtpPassword"] = "secret";
        return config;
    }

    private static Dictionary<string, string> SmtpConfig() => new()
    {
        ["SmtpHost"] = "smtp.example.com",
        ["SmtpTo"] = "to@example.com",
    };

    private static NotificationsPlugin CreatePlugin(Dictionary<string, string> config, ISmtpClient smtp, CapturingLogger? logger = null)
    {
        logger ??= new CapturingLogger();
        var egress = new TestHttpEgress(Substitute.For<IHttpClientFactory>());
        return new NotificationsPlugin(
            Guid.NewGuid(),
            config,
            logger,
            new WebhookNotifier(egress, logger),
            new SmtpNotifier(logger, () => smtp),
            new FcmNotifier(egress, logger),
            new ApnsNotifier(egress, logger),
            Substitute.For<IPluginHostServices>());
    }
}
