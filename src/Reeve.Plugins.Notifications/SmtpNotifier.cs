using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace Reeve.Plugins.Notifications;

public sealed partial class SmtpNotifier
{
    private readonly ILogger logger;
    private readonly Func<ISmtpClient> clientFactory;

    public SmtpNotifier(ILogger logger) : this(logger, () => new SmtpClient()) { }

    internal SmtpNotifier(ILogger logger, Func<ISmtpClient> clientFactory)
    {
        this.logger = logger;
        this.clientFactory = clientFactory;
    }

    public async Task SendAsync(
        string host,
        int port,
        SecureSocketOptions secureSocketOptions,
        string? username,
        string? password,
        string from,
        string to,
        string title,
        string message,
        CancellationToken cancellationToken,
        bool throwOnFailure = false)
    {
        try
        {
            var mimeMessage = new MimeMessage();
            mimeMessage.From.Add(MailboxAddress.Parse(from));
            mimeMessage.To.Add(MailboxAddress.Parse(to));
            mimeMessage.Subject = title;
            mimeMessage.Body = new TextPart("plain") { Text = message };

            using var client = clientFactory();
            await client.ConnectAsync(host, port, secureSocketOptions, cancellationToken);

            if (!string.IsNullOrWhiteSpace(username) && !string.IsNullOrWhiteSpace(password))
            {
                if (secureSocketOptions == SecureSocketOptions.Auto && !client.IsSecure)
                {
                    throw new InvalidOperationException(
                        "The SMTP server did not offer TLS, so the password was not sent. Set SmtpSecurity to StartTls or "
                        + "SslOnConnect for a server that supports TLS, or to None to send the password in plaintext on purpose.");
                }

                await client.AuthenticateAsync(username, password, cancellationToken);
            }

            await client.SendAsync(new SendRequest(mimeMessage), cancellationToken);
            await client.DisconnectAsync(true, cancellationToken);

            LogEmailSent(logger, to);
        }
        catch (Exception ex)
        {
            if (throwOnFailure)
            {
                throw;
            }

            logger.LogError(ex, "Failed to send email notification to {To}", to);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Successfully sent email notification to {To}")]
    private static partial void LogEmailSent(ILogger logger, string to);
}
