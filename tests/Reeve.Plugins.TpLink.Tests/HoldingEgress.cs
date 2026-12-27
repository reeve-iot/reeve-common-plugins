using Reeve.PluginAbstractions;

namespace Reeve.Plugins.TpLink.Tests;

internal sealed class HeldRequest
{
    private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Reached => reached.Task;

    public Task Cancelled => cancelled.Task;

    public void Release() => released.TrySetResult();

    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        await using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
        reached.TrySetResult();
        await released.Task;
    }
}

internal sealed class HoldingEgress : IHttpEgress
{
    private readonly Lock gate = new();
    private HeldRequest? held;
    private Task? breaksAfter;
    private int requestsUntilHeld;
    private int openClients;

    public Action? BeforeNextClient { get; set; }

    public int OpenClients => Volatile.Read(ref openClients);

    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null)
    {
        var before = BeforeNextClient;
        BeforeNextClient = null;
        before?.Invoke();
        Interlocked.Increment(ref openClients);
        return new HttpClient(new Handler(this)) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public HeldRequest Hold(int atRequest)
    {
        lock (gate)
        {
            requestsUntilHeld = atRequest;
            return held = new HeldRequest();
        }
    }

    public void BreakNextAfter(Task signal)
    {
        lock (gate)
        {
            breaksAfter = signal;
        }
    }

    private (HeldRequest? Held, Task? BreaksAfter) Next()
    {
        lock (gate)
        {
            if (requestsUntilHeld > 0 && --requestsUntilHeld == 0)
            {
                return (held, null);
            }

            var breaks = requestsUntilHeld == 0 ? breaksAfter : null;
            breaksAfter = breaks is null ? breaksAfter : null;
            return (null, breaks);
        }
    }

    private sealed class Handler(HoldingEgress owner) : DelegatingHandler(new SocketsHttpHandler { UseProxy = false })
    {
        private int disposed;

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                Interlocked.Decrement(ref owner.openClients);
            }

            base.Dispose(disposing);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (hold, breaksAfter) = owner.Next();
            if (hold is not null)
            {
                await hold.WaitAsync(cancellationToken);
                return await base.SendAsync(request, CancellationToken.None);
            }

            if (breaksAfter is not null)
            {
                await breaksAfter;
                throw new InvalidDataException("The connection is broken in an unexpected way.");
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }
}
