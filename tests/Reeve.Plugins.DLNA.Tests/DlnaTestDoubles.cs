using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;

namespace Reeve.Plugins.DLNA.Tests;

internal sealed class FakeHttpEgress : IHttpEgress
{
    public System.Net.Http.HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) => new();
}

internal sealed class TimingOutHttpEgress : IHttpEgress
{
    private volatile Func<System.Net.Http.HttpRequestMessage, bool>? timesOut;

    public void StartTimingOut() => timesOut = _ => true;

    public void StartTimingOut(string action) =>
        timesOut = request => request.Headers.TryGetValues("SOAPACTION", out var actions)
            && actions.Any(a => a.Contains($"#{action}\"", StringComparison.Ordinal));

    public void StopTimingOut() => timesOut = null;

    public System.Net.Http.HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) =>
        new(new TimingOutHandler(this) { InnerHandler = new System.Net.Http.HttpClientHandler() });

    private sealed class TimingOutHandler(TimingOutHttpEgress egress) : System.Net.Http.DelegatingHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) =>
            egress.timesOut?.Invoke(request) is true
                ? throw new TaskCanceledException("The request timed out.", new TimeoutException())
                : base.SendAsync(request, cancellationToken);
    }
}

internal sealed class FakeLease(string resourceId) : IPluginConnectionLease
{
    private bool lost;
    public string ResourceId => resourceId;
    public void SetLost() => lost = true;
    public Task<bool> IsStillOwnedAsync(CancellationToken ct = default) => Task.FromResult(!lost);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class FakeOwnership(bool granted) : IPluginConnectionOwnership
{
    public FakeLease? Last { get; private set; }
    public bool IsMultiReplica => true;
    public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken ct = default)
    {
        if (!granted) return Task.FromResult<IPluginConnectionLease?>(null);
        Last = new FakeLease(resourceId);
        return Task.FromResult<IPluginConnectionLease?>(Last);
    }
}
