using MailKit.Security;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Notifications;

public sealed class NotificationsPlugin : INotificationSink
{
    private const string ApnsTeamIdKey = "ApnsTeamId";

    public const string WebhookUrlKey = "WebhookUrl";
    internal const string SmtpSecurityKey = "SmtpSecurity";

    internal static readonly IReadOnlyList<SecureSocketOptions> SmtpSecurityModes =
    [
        SecureSocketOptions.Auto,
        SecureSocketOptions.StartTls,
        SecureSocketOptions.SslOnConnect,
        SecureSocketOptions.None,
    ];

    private readonly WebhookNotifier webhookNotifier;
    private readonly SmtpNotifier smtpNotifier;
    private readonly FcmNotifier fcmNotifier;
    private readonly ApnsNotifier apnsNotifier;
    private readonly IPluginHostServices hostServices;
    private readonly IReadOnlyDictionary<string, string> config;

    public NotificationsPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
    {
        this.config = config;
        this.hostServices = hostServices;
        var egress = hostServices.TryGet<IHttpEgress>()
            ?? throw new InvalidOperationException("Notifications plugin requires the 'http.outbound' capability.");
        this.webhookNotifier = new WebhookNotifier(egress, hostServices.Logger);
        this.smtpNotifier = new SmtpNotifier(hostServices.Logger);
        this.fcmNotifier = new FcmNotifier(egress, hostServices.Logger);
        this.apnsNotifier = new ApnsNotifier(egress, hostServices.Logger);
    }

    internal NotificationsPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, ILogger logger, WebhookNotifier webhookNotifier, SmtpNotifier smtpNotifier, FcmNotifier fcmNotifier, ApnsNotifier apnsNotifier, IPluginHostServices hostServices)
    {
        this.config = config;
        this.webhookNotifier = webhookNotifier;
        this.smtpNotifier = smtpNotifier;
        this.fcmNotifier = fcmNotifier;
        this.apnsNotifier = apnsNotifier;
        this.hostServices = hostServices;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private IPushDeviceAccess RequirePush() =>
        hostServices.TryGet<IPushDeviceAccess>()
            ?? throw new InvalidOperationException("Notifications plugin requires the 'users.push' capability.");

    public PluginHealthReport GetHealth() =>
        TryReadSmtpSecurity(out _, out var securityError)
            ? new(PluginHealthStatus.Healthy, "Notifications plugin is ready.", DateTimeOffset.UtcNow)
            : new(PluginHealthStatus.NotConfigured, securityError, DateTimeOffset.UtcNow);

    public async Task SendNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default)
    {
        var deliveries = new List<(string Channel, Task Delivery)>();

        AddWebhookDelivery(deliveries, title, message, level, cancellationToken);
        AddSmtpDelivery(deliveries, title, message, cancellationToken);

        var fcmConfigured = config.TryGetValue("FcmServiceAccountJson", out var fcmServiceAccountJson) && !string.IsNullOrWhiteSpace(fcmServiceAccountJson);
        var apnsConfigured = ApnsConfigured();
        var noDevice = false;
        if (userId.HasValue && (fcmConfigured || apnsConfigured))
        {
            noDevice = await AddPushDeliveriesAsync(deliveries, userId.Value, fcmServiceAccountJson, fcmConfigured, apnsConfigured, title, message, cancellationToken);
        }

        if (deliveries.Count == 0)
        {
            throw new InvalidOperationException(DescribeNoChannel(userId.HasValue, fcmConfigured || apnsConfigured, noDevice));
        }

        await Task.WhenAll(deliveries.Select(d => d.Delivery)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        ThrowOnUndelivered(deliveries, cancellationToken);
    }

    private void AddWebhookDelivery(List<(string Channel, Task Delivery)> deliveries, string title, string message, string? level, CancellationToken cancellationToken)
    {
        if (!config.TryGetValue(WebhookUrlKey, out var webhookUrl) || string.IsNullOrWhiteSpace(webhookUrl))
            return;

        var method = config.TryGetValue("WebhookMethod", out var m) ? m : "POST";
        deliveries.Add(("Webhook", webhookNotifier.SendAsync(webhookUrl, method, title, message, level ?? "info", cancellationToken, throwOnFailure: true)));
    }

    private void AddSmtpDelivery(List<(string Channel, Task Delivery)> deliveries, string title, string message, CancellationToken cancellationToken)
    {
        if (config.TryGetValue("SmtpHost", out var smtpHost) && !string.IsNullOrWhiteSpace(smtpHost))
        {
            deliveries.Add(("SMTP", SendEmailAsync(smtpHost, title, message, cancellationToken)));
        }
    }

    private async Task<bool> AddPushDeliveriesAsync(
        List<(string Channel, Task Delivery)> deliveries, Guid userId, string? fcmServiceAccountJson, bool fcmConfigured, bool apnsConfigured,
        string title, string message, CancellationToken cancellationToken)
    {
        IReadOnlyList<PushDeviceInfo>? devices = null;
        Exception? lookupFailure = null;
        try
        {
            devices = await RequirePush().GetPushDevicesAsync(userId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            lookupFailure = ex;
        }

        if (lookupFailure is not null)
        {
            if (fcmConfigured) deliveries.Add(("FCM", Task.FromException(lookupFailure)));
            if (apnsConfigured) deliveries.Add(("APNs", Task.FromException(lookupFailure)));
            return false;
        }

        var fcmDevices = FcmDevices(devices!, apnsConfigured);
        if (fcmConfigured && fcmDevices.Count > 0)
            deliveries.Add(("FCM", fcmNotifier.SendAsync(fcmServiceAccountJson!, fcmDevices, title, message, cancellationToken, throwOnFailure: true, DeletePushDevice(cancellationToken))));
        if (apnsConfigured && devices!.Any(d => d.Platform.Equals("ios", StringComparison.OrdinalIgnoreCase)))
            deliveries.Add(("APNs", SendApnsAsync(devices!, title, message, cancellationToken)));
        return deliveries.Count == 0;
    }

    private static void ThrowOnUndelivered(List<(string Channel, Task Delivery)> deliveries, CancellationToken cancellationToken)
    {
        var unreachable = deliveries.Where(d => AllDevicesUnregistered(d.Delivery)).ToList();
        if (unreachable.Count == deliveries.Count)
        {
            throw new InvalidOperationException(
                "No notification channel applies: every push device of the user was reported unregistered and removed.");
        }

        var failures = deliveries.Except(unreachable).Where(d => !d.Delivery.IsCompletedSuccessfully).ToList();
        if (failures.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reasons = failures.Select(f => $"{f.Channel}: {DescribeFailure(f.Delivery)}");
            throw new InvalidOperationException(
                $"The notification was not delivered to {string.Join("; ", reasons)}",
                new AggregateException(failures.Where(f => f.Delivery.Exception is not null).SelectMany(f => f.Delivery.Exception!.InnerExceptions)));
        }
    }

    private bool ApnsConfigured() =>
        config.TryGetValue(ApnsTeamIdKey, out var apnsTeamId) && !string.IsNullOrWhiteSpace(apnsTeamId);

    private static bool AllDevicesUnregistered(Task delivery) =>
        delivery.Exception?.InnerExceptions is [PushDeviceUnregisteredException];

    private static IReadOnlyList<PushDeviceInfo> FcmDevices(IReadOnlyList<PushDeviceInfo> devices, bool apnsConfigured) =>
        apnsConfigured ? devices.Where(d => !d.Platform.Equals("ios", StringComparison.OrdinalIgnoreCase)).ToList() : devices;

    private Func<Guid, Task> DeletePushDevice(CancellationToken cancellationToken) =>
        deviceId => RequirePush().DeletePushDeviceAsync(deviceId, cancellationToken);

    private static string DescribeNoChannel(bool hasUser, bool pushConfigured, bool noDevice) =>
        noDevice
            ? "No notification channel applies: only push channels apply to this notification and the user has no registered device they can reach."
            : pushConfigured && !hasUser
                ? "No notification channel applies: only push channels are configured, and they need a user, which this notification does not have."
                : "No notification channel is configured (WebhookUrl, SmtpHost, FcmServiceAccountJson or ApnsTeamId).";

    private static string DescribeFailure(Task delivery) =>
        delivery.Exception is { } error
            ? string.Join(" ", error.Flatten().InnerExceptions.Select(e => e.Message).Distinct())
            : "the delivery timed out.";

    private Task SendEmailAsync(string smtpHost, string title, string message, CancellationToken cancellationToken)
    {
        if (!TryReadSmtpSecurity(out var secureSocketOptions, out var securityError))
            return Task.FromException(new InvalidOperationException(securityError));
        var to = config.TryGetValue("SmtpTo", out var t) ? t : string.Empty;
        if (string.IsNullOrWhiteSpace(to))
            return Task.FromException(new InvalidOperationException("The SMTP 'To' address is not configured."));

        var port = config.TryGetValue("SmtpPort", out var p) && int.TryParse(p, out var portVal) ? portVal : 587;
        config.TryGetValue("SmtpUsername", out var username);
        config.TryGetValue("SmtpPassword", out var password);
        var from = config.TryGetValue("SmtpFrom", out var f) ? f : "reeve@example.com";
        return smtpNotifier.SendAsync(smtpHost, port, secureSocketOptions, username, password, from, to, title, message, cancellationToken, throwOnFailure: true);
    }

    private Task SendApnsAsync(IReadOnlyList<PushDeviceInfo> devices, string title, string message, CancellationToken cancellationToken)
    {
        if (MissingApnsField() is { } missing)
            return Task.FromException(new InvalidOperationException($"APNs {missing} is not configured."));

        return apnsNotifier.SendAsync(
            config["ApnsP8Key"], config["ApnsKeyId"], config[ApnsTeamIdKey], config["ApnsBundleId"],
            devices, title, message, DeletePushDevice(cancellationToken), throwOnFailure: true, cancellationToken: cancellationToken);
    }

    public async Task<IReadOnlyCollection<NotificationChannelResult>> TestNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default)
    {
        var results = new List<NotificationChannelResult>();

        await TestWebhookAsync(results, title, message, level ?? "info", cancellationToken);
        await TestSmtpAsync(results, title, message, cancellationToken);
        await TestFcmAsync(results, title, message, userId, cancellationToken);
        await TestApnsAsync(results, title, message, userId, cancellationToken);

        return results;
    }

    private async Task TestWebhookAsync(List<NotificationChannelResult> results, string title, string message, string level, CancellationToken cancellationToken)
    {
        if (!config.TryGetValue(WebhookUrlKey, out var webhookUrl) || string.IsNullOrWhiteSpace(webhookUrl))
            return;

        try
        {
            var method = config.TryGetValue("WebhookMethod", out var m) ? m : "POST";
            await webhookNotifier.SendAsync(webhookUrl, method, title, message, level, cancellationToken, throwOnFailure: true);
            results.Add(new NotificationChannelResult("Webhook", true, null));
        }
        catch (Exception ex)
        {
            results.Add(new NotificationChannelResult("Webhook", false, ex.Message));
        }
    }

    private async Task TestSmtpAsync(List<NotificationChannelResult> results, string title, string message, CancellationToken cancellationToken)
    {
        if (!config.TryGetValue("SmtpHost", out var smtpHost) || string.IsNullOrWhiteSpace(smtpHost))
            return;

        try
        {
            var port = config.TryGetValue("SmtpPort", out var p) && int.TryParse(p, out var portVal) ? portVal : 587;
            if (!TryReadSmtpSecurity(out var secureSocketOptions, out var securityError))
                throw new InvalidOperationException(securityError);
            config.TryGetValue("SmtpUsername", out var username);
            config.TryGetValue("SmtpPassword", out var password);
            var from = config.TryGetValue("SmtpFrom", out var f) ? f : "reeve@example.com";
            var to = config.TryGetValue("SmtpTo", out var t) ? t : string.Empty;

            if (!string.IsNullOrWhiteSpace(to))
            {
                await smtpNotifier.SendAsync(smtpHost, port, secureSocketOptions, username, password, from, to, title, message, cancellationToken, throwOnFailure: true);
                results.Add(new NotificationChannelResult("SMTP", true, null));
            }
            else
            {
                results.Add(new NotificationChannelResult("SMTP", false, "SMTP 'To' address is not configured."));
            }
        }
        catch (Exception ex)
        {
            results.Add(new NotificationChannelResult("SMTP", false, ex.Message));
        }
    }

    private async Task TestFcmAsync(List<NotificationChannelResult> results, string title, string message, Guid? userId, CancellationToken cancellationToken)
    {
        if (!config.TryGetValue("FcmServiceAccountJson", out var fcmServiceAccountJson) || string.IsNullOrWhiteSpace(fcmServiceAccountJson))
            return;

        if (!userId.HasValue)
        {
            results.Add(new NotificationChannelResult("FCM", false, "FCM test requires a valid userId."));
            return;
        }

        try
        {
            await SendFcmNotificationAsync(userId.Value, title, message, fcmServiceAccountJson, cancellationToken);
            results.Add(new NotificationChannelResult("FCM", true, null));
        }
        catch (Exception ex)
        {
            results.Add(new NotificationChannelResult("FCM", false, ex.Message));
        }
    }

    private async Task TestApnsAsync(List<NotificationChannelResult> results, string title, string message, Guid? userId, CancellationToken cancellationToken)
    {
        if (!ApnsConfigured())
            return;

        if (!userId.HasValue)
        {
            results.Add(new NotificationChannelResult("APNs", false, "APNs test requires a valid userId."));
            return;
        }

        try
        {
            await SendApnsNotificationAsync(userId.Value, title, message, cancellationToken);
            results.Add(new NotificationChannelResult("APNs", true, null));
        }
        catch (Exception ex)
        {
            results.Add(new NotificationChannelResult("APNs", false, ex.Message));
        }
    }

    private bool TryReadSmtpSecurity(out SecureSocketOptions options, out string error)
    {
        error = string.Empty;
        if (!config.TryGetValue(SmtpSecurityKey, out var value) || string.IsNullOrWhiteSpace(value))
        {
            options = SecureSocketOptions.Auto;
            return true;
        }

        foreach (var mode in SmtpSecurityModes)
        {
            if (mode.ToString() == value)
            {
                options = mode;
                return true;
            }
        }

        options = SecureSocketOptions.Auto;
        error = $"SMTP security '{value}' is not one of {string.Join(", ", SmtpSecurityModes)}.";
        return false;
    }

    private async Task SendFcmNotificationAsync(Guid userId, string title, string message, string serviceAccountJson, CancellationToken cancellationToken)
    {
        var devices = FcmDevices(await RequirePush().GetPushDevicesAsync(userId, cancellationToken), ApnsConfigured());
        if (devices.Count == 0)
            throw new InvalidOperationException("The user has no registered push device.");

        await fcmNotifier.SendAsync(serviceAccountJson, devices, title, message, cancellationToken, throwOnFailure: true, DeletePushDevice(cancellationToken));
    }

    private async Task SendApnsNotificationAsync(Guid userId, string title, string message, CancellationToken cancellationToken)
    {
        if (MissingApnsField() is { } missing)
            throw new InvalidOperationException($"APNs {missing} is not configured.");

        var devices = await RequirePush().GetPushDevicesAsync(userId, cancellationToken);
        if (devices.Count == 0)
            throw new InvalidOperationException("The user has no registered push device.");

        await SendApnsAsync(devices, title, message, cancellationToken);
    }

    private string? MissingApnsField() =>
        new (string Key, string Label)[]
            {
                ("ApnsP8Key", "P8 key"),
                ("ApnsKeyId", "key ID"),
                (ApnsTeamIdKey, "team ID"),
                ("ApnsBundleId", "bundle ID"),
            }
            .FirstOrDefault(f => !config.TryGetValue(f.Key, out var value) || string.IsNullOrWhiteSpace(value))
            .Label;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
