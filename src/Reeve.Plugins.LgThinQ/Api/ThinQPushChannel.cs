using System.Net.Security;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.LgThinQ.Api;

internal sealed class ThinQPushChannel(
    ThinQApi api, string clientId, RemoteCertificateValidationCallback trust, Func<JsonObject, Task> onMessage, Action onClosed, TimeProvider clock)
    : IAsyncDisposable
{
    private static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LongestRetry = TimeSpan.FromMinutes(30);

    private ThinQPushCredentials? credentials;
    private ThinQPush? push;
    private DateTimeOffset retryAt = DateTimeOffset.MinValue;
    private int failures;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(15);

    public bool HasCredentials => credentials is not null;

    public bool IsConnected => push is { IsConnected: true };

    public string? Problem { get; private set; }

    public async Task<bool> EnsureAsync(CancellationToken ct)
    {
        if (IsConnected || clock.GetUtcNow() < retryAt)
        {
            return false;
        }

        await CloseAsync().ConfigureAwait(false);
        try
        {
            credentials ??= await ThinQPushCredentials.RequestAsync(api, ct).ConfigureAwait(false);
            push = await ThinQPush.ConnectAsync(credentials, clientId, trust, onMessage, onClosed, Timeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not (HttpRequestException or ThinQApiException { ConcernsWholeAccount: true }))
        {
            Problem = ex is OperationCanceledException ? "the push server did not answer in time." : ex.GetBaseException().Message;
            var delay = FirstRetry * Math.Pow(2, Math.Min(failures++, 5));
            retryAt = clock.GetUtcNow() + (delay > LongestRetry ? LongestRetry : delay);
            return false;
        }

        Problem = null;
        failures = 0;
        return !push.ResumedSession;
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        credentials?.Dispose();
    }

    private async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref push, null) is { } open)
        {
            await open.DisposeAsync().ConfigureAwait(false);
        }
    }
}
