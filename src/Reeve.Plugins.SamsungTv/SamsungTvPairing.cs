using System.Collections.Concurrent;

namespace Reeve.Plugins.SamsungTv;

internal enum PairingStatus { Paired, Refused, NotAccepted, Unreachable }

internal sealed record PairingOutcome(PairingStatus Status, bool Tls = false, string? Token = null);

internal sealed class SamsungTvPairings
{
    private readonly ConcurrentDictionary<string, Session> sessions = new(StringComparer.Ordinal);

    internal TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(5);

    internal TimeSpan KeepAlive { get; set; } = TimeSpan.FromSeconds(20);

    internal TimeSpan AcceptTimeout { get; set; } = TimeSpan.FromSeconds(120);

    public void Start(string flowId, string host, SamsungTvPorts ports, bool tlsOnly)
    {
        var stop = new CancellationTokenSource();
        var session = new Session(stop, Task.Run(() => PairAsync(host, ports, tlsOnly, stop.Token), CancellationToken.None));
        sessions.AddOrUpdate(flowId, session, (_, previous) =>
        {
            previous.Stop.Cancel();
            return session;
        });
    }

    public PairingOutcome? Result(string flowId)
    {
        if (!sessions.TryGetValue(flowId, out var session))
            return null;
        if (!session.Outcome.IsCompleted) return null;
        sessions.TryRemove(flowId, out _);
        return session.Outcome.IsCompletedSuccessfully ? session.Outcome.Result : new PairingOutcome(PairingStatus.Unreachable);
    }

    public Task WhenDecidedAsync(string flowId) =>
        sessions.TryGetValue(flowId, out var session) ? session.Outcome : Task.CompletedTask;

    public void Stop(string flowId)
    {
        if (sessions.TryRemove(flowId, out var session)) session.Stop.Cancel();
    }

    private async Task<PairingOutcome> PairAsync(string host, SamsungTvPorts ports, bool tlsOnly, CancellationToken ct)
    {
        foreach (var tls in tlsOnly ? [true] : new[] { true, false })
        {
            var endpoint = new ChannelEndpoint(host, ports.For(tls), tls, KeepAlive);
            var opened = await SamsungTvChannel.OpenAsync(endpoint, token: null, ConnectTimeout, AcceptTimeout, ct).ConfigureAwait(false);
            if (opened.Channel is { } channel) await channel.DisposeAsync().ConfigureAwait(false);
            switch (opened.Status)
            {
                case ChannelOpenStatus.Connected:
                    return new PairingOutcome(PairingStatus.Paired, tls, opened.Token);
                case ChannelOpenStatus.Unauthorized when tls:
                    return new PairingOutcome(PairingStatus.Refused);
                case ChannelOpenStatus.TimedOut:
                    return new PairingOutcome(PairingStatus.NotAccepted);
            }
        }
        return new PairingOutcome(PairingStatus.Unreachable, Tls: tlsOnly);
    }

    private sealed record Session(CancellationTokenSource Stop, Task<PairingOutcome> Outcome);
}
