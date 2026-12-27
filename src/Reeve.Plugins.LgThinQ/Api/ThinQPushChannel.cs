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

    private static readonly TimeSpan CertificateInterval = TimeSpan.FromDays(1);

    private readonly ThinQBackoff backoff = new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(30));

    private ThinQPushCredentials? credentials;
    private ThinQPush? push;
    private DateTimeOffset credentialsFrom;
    private DateTimeOffset openedAt;
    private DateTimeOffset retryAt = DateTimeOffset.MinValue;
    private int refusedInARow;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(15);

    public bool HasCredentials => credentials is not null;

    public bool IsConnected => push is { IsConnected: true };

    public string? Problem { get; private set; }

    public async Task<bool> EnsureAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (IsConnected)
        {
            if (now - openedAt >= ThinQBackoff.Lasting)
            {
                backoff.Reset();
                Problem = null;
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
        if (now - openedAt >= ThinQBackoff.Lasting)
        {
            backoff.Reset();
            return;
        }

        var delay = backoff.Next();
        retryAt = now + delay;
        Problem = $"LG's push server closed the connection {backoff.Failures} time(s) within an hour of opening it. The likely cause is " +
            "another Reeve host that uses the same client id, such as a restored backup; only one may run. Changes can appear late.";
        LogClosedEarly(logger, now - openedAt, backoff.Failures, delay);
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
        openedAt = clock.GetUtcNow();
        if (backoff.Failures == 0)
        {
            Problem = null;
        }

        return !push.ResumedSession;
    }

    private void TakeRefusal(string reason)
    {
        var now = clock.GetUtcNow();
        var delay = backoff.Next();
        retryAt = now + delay;
        Problem = $"LG's push connection is down, so changes appear only at each refresh: {reason}";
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
        Message = "LG ThinQ: the push connection was closed after {Lasted} ({Count} in a row); opening it again in {Delay}. Another host may use the same client id.")]
    private static partial void LogClosedEarly(ILogger logger, TimeSpan lasted, int count, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Warning, Message = "LG ThinQ: the push connection could not be opened: {Reason} Trying again in {Delay}.")]
    private static partial void LogRefused(ILogger logger, string reason, TimeSpan delay);
}
