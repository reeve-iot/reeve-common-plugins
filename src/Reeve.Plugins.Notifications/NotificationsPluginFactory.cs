using MailKit.Security;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Notifications;

public sealed class NotificationsPluginFactory : IPluginFactory
{
    public string PluginTypeId => "notifications";
    public string DisplayName => "Notifications (Webhook, Email, FCM)";
    public string Description => "Delivers notifications by webhook, email (SMTP) and push (FCM and APNs).";
    public PluginCategory Category => PluginCategory.Output;

    public IReadOnlyList<string> RequestedPermissions =>
        new[] { PluginPermissions.HttpOutbound, PluginPermissions.UsersPush };

    public IReadOnlyList<string> RequestedHosts { get; } =
    [
        PluginHostTokens.FromConfig(NotificationsPlugin.WebhookUrlKey, PluginConfigHostMode.Url),
        FcmNotifier.Host,
        ApnsNotifier.Host,
    ];

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(NotificationsPlugin.WebhookUrlKey, "Webhook URL", PluginConfigFieldType.Text, Required: false, Sensitive: true, DefaultValue: null, Description: "The URL to send the notification to."),
        new PluginConfigField("WebhookMethod", "Webhook Method", PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: "POST", Description: "The HTTP method to use (e.g. POST, PUT)."),

        new PluginConfigField("SmtpHost", "SMTP Host", PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: null, Description: "The hostname of the SMTP server."),
        new PluginConfigField("SmtpPort", "SMTP Port", PluginConfigFieldType.Integer, Required: false, Sensitive: false, DefaultValue: "587", Description: "The port of the SMTP server."),
        new PluginConfigField(NotificationsPlugin.SmtpSecurityKey, "SMTP security", PluginConfigFieldType.Select, Required: true, Sensitive: false, DefaultValue: nameof(SecureSocketOptions.Auto), Description: "How the connection to the SMTP server is encrypted. Automatic uses implicit TLS on port 465 and STARTTLS when the server offers it on any other port.")
        {
            Options =
            [
                new PluginConfigFieldOption(nameof(SecureSocketOptions.Auto), "Automatic"),
                new PluginConfigFieldOption(nameof(SecureSocketOptions.StartTls), "STARTTLS, required (port 587)"),
                new PluginConfigFieldOption(nameof(SecureSocketOptions.SslOnConnect), "Implicit TLS (port 465)"),
                new PluginConfigFieldOption(nameof(SecureSocketOptions.None), "No encryption"),
            ],
        },
        new PluginConfigField("SmtpUsername", "SMTP Username", PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: null, Description: "The username for the SMTP server."),
        new PluginConfigField("SmtpPassword", "SMTP Password", PluginConfigFieldType.Password, Required: false, Sensitive: true, DefaultValue: null, Description: "The password for the SMTP server."),
        new PluginConfigField("SmtpFrom", "From Email", PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: "reeve@example.com", Description: "The email address to send from."),
        new PluginConfigField("SmtpTo", "To Email", PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: null, Description: "The destination email address."),

        new PluginConfigField("FcmServiceAccountJson", "FCM Service Account JSON", PluginConfigFieldType.LargeText, Required: false, Sensitive: true, DefaultValue: null, Description: "The Firebase Cloud Messaging service account JSON key."),

        new PluginConfigField("ApnsP8Key", "APNs P8 Private Key", PluginConfigFieldType.LargeText, Required: false, Sensitive: true, DefaultValue: null, Description: "The Apple Push Notification service .p8 private EC key (PEM content)."),
        new PluginConfigField("ApnsKeyId", "APNs Key ID", PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: null, Description: "The 10-character Key ID associated with the APNs P8 key."),
        new PluginConfigField("ApnsTeamId", "APNs Team ID", PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: null, Description: "The Apple Developer Team ID."),
        new PluginConfigField("ApnsBundleId", "APNs Bundle ID", PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: null, Description: "The app bundle ID (e.g. com.example.myapp)."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new NotificationsPlugin(instanceId, config, host);
}
