using System.Net.Security;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.LgThinQ.Api;

internal sealed partial class ThinQPushChannel(
    ThinQApi api, string clientId, RemoteCertificateValidationCallback trust, Func<JsonObject, Task> onMessage, Action onClosed,
    TimeProvider clock, ILogger logger)
    : IAsyncDisposable
{
    private const int FailuresBeforeNewCertificate = 5;
    private const int ClosuresThatFitASecondHost = 3;

    private static readonly TimeSpan CertificateInterval = TimeSpan.FromDays(1);

    private readonly ThinQBackoff backoff = new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(30));

    private ThinQPushCredentials? credentials;
    private ThinQPush? push;
    private DateTimeOffset credentialsFrom;
    private DateTimeOffset openedAt;
    private DateTimeOffset retryAt = DateTimeOffset.MinValue;
    private readonly List<DateTimeOffset> closures = [];
    private int refusedInARow;
    private int closedEarly;
    private string? refusal;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(15);

    public bool HasCredentials => credentials is not null;

    public bool IsConnected => push is { IsConnected: true };

    public string? Problem =>
        this switch
        {
            { refusal: { } reason } => $"LG's push connection is down, so changes appear only at each refresh: {reason}",
            { closedEarly: >= ClosuresThatFitASecondHost } =>
                $"LG's push server closed the connection {closedEarly} times in a row soon after it was opened. The likely cause is another " +
                "Reeve host that uses the same client id, such as a restored backup; only one may run. Changes can appear late.",
            { HasCredentials: true, IsConnected: false } =>
                $"LG's push server closed the connection. It is opened again at {retryAt:HH:mm} UTC; until then changes appear only at each refresh.",
            _ => null,
        };

    public string? Note => closures.Count == 0 ? null : $"LG's push connection is open; it was closed {closures.Count} time(s) in the last hour.";

    public async Task<bool> EnsureAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        closures.RemoveAll(closure => now - closure >= ThinQBackoff.Lasting);
        if (IsConnected)
        {
            if (now - openedAt >= ThinQBackoff.Lasting)
            {
                backoff.Reset();
                closedEarly = 0;
            }

            return false;
        }

        if (push is not null)
        {
            await CloseAsync().ConfigureAwait(false);
            TakeClosure(now);
        }

        return now >= retryAt && await OpenAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        credentials?.Dispose();
    }

    private void TakeClosure(DateTimeOffset now)
    {
        closures.Add(now);
        if (now - openedAt >= ThinQBackoff.Lasting)
        {
            backoff.Reset();
            closedEarly = 0;
            return;
        }

        var delay = backoff.Next();
        retryAt = now + delay;
        LogClosedEarly(logger, now - openedAt, ++closedEarly, delay);
        if (closedEarly == ClosuresThatFitASecondHost)
        {
            LogSecondHost(logger);
        }
    }

    private async Task<bool> OpenAsync(CancellationToken ct)
    {
        try
        {
            if (credentials is null)
            {
                credentials = await ThinQPushCredentials.RequestAsync(api, ct).ConfigureAwait(false);
                credentialsFrom = clock.GetUtcNow();
            }

            push = await ThinQPush.ConnectAsync(credentials, clientId, trust, onMessage, onClosed, Timeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not (HttpRequestException or ThinQApiException { ConcernsWholeAccount: true }))
        {
            TakeRefusal(ex is OperationCanceledException ? "the push server did not answer in time." : ex.GetBaseException().Message);
            return false;
        }

        refusedInARow = 0;
        refusal = null;
        openedAt = clock.GetUtcNow();
        return !push.ResumedSession;
    }

    private void TakeRefusal(string reason)
    {
        var now = clock.GetUtcNow();
        var delay = backoff.Next();
        retryAt = now + delay;
        refusal = reason;
        LogRefused(logger, reason, delay);
        if (++refusedInARow >= FailuresBeforeNewCertificate && now - credentialsFrom >= CertificateInterval)
        {
            refusedInARow = 0;
            Interlocked.Exchange(ref credentials, null)?.Dispose();
        }
    }

    private async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref push, null) is { } open)
        {
            await open.DisposeAsync().ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "LG ThinQ: the push connection was closed after {Lasted} ({Count} in a row); opening it again in {Delay}.")]
    private static partial void LogClosedEarly(ILogger logger, TimeSpan lasted, int count, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "LG ThinQ: the push connection keeps being closed soon after it is opened; another host probably uses the same client id.")]
    private static partial void LogSecondHost(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "LG ThinQ: the push connection could not be opened: {Reason} Trying again in {Delay}.")]
    private static partial void LogRefused(ILogger logger, string reason, TimeSpan delay);
}
