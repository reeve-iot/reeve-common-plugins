using System.Collections.Concurrent;

namespace Reeve.Plugins.SamsungTv;

internal enum PairingStatus { Paired, Refused, NotAccepted, Unreachable }

internal sealed record PairingOutcome(PairingStatus Status, int Port = 0, string? Token = null);

internal sealed class SamsungTvPairings
{
    private readonly ConcurrentDictionary<string, Session> sessions = new(StringComparer.Ordinal);

    internal TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(5);

    internal TimeSpan AcceptTimeout { get; set; } = TimeSpan.FromSeconds(120);

    public void Start(string flowId, string host)
    {
        var stop = new CancellationTokenSource();
        var session = new Session(stop, Task.Run(() => PairAsync(host, stop.Token), CancellationToken.None));
        sessions.AddOrUpdate(flowId, session, (_, previous) =>
        {
            previous.Stop.Cancel();
            return session;
        });
    }

    public PairingOutcome? Result(string flowId)
    {
        if (!sessions.TryGetValue(flowId, out var session))
            return new PairingOutcome(PairingStatus.Unreachable);
        if (!session.Outcome.IsCompleted) return null;
        sessions.TryRemove(flowId, out _);
        return session.Outcome.IsCompletedSuccessfully ? session.Outcome.Result : new PairingOutcome(PairingStatus.Unreachable);
    }

    public void Stop(string flowId)
    {
        if (sessions.TryRemove(flowId, out var session)) session.Stop.Cancel();
    }

    private async Task<PairingOutcome> PairAsync(string host, CancellationToken ct)
    {
        foreach (var port in new[] { SamsungTvSettings.TlsPort, SamsungTvSettings.PlainPort })
        {
            var opened = await SamsungTvChannel.OpenAsync(host, port, token: null, ConnectTimeout, AcceptTimeout, ct).ConfigureAwait(false);
            if (opened.Channel is { } channel) await channel.DisposeAsync().ConfigureAwait(false);
            switch (opened.Status)
            {
                case ChannelOpenStatus.Connected:
                    return new PairingOutcome(PairingStatus.Paired, port, opened.Token);
                case ChannelOpenStatus.Unauthorized when port == SamsungTvSettings.TlsPort:
                    return new PairingOutcome(PairingStatus.Refused);
                case ChannelOpenStatus.TimedOut:
                    return new PairingOutcome(PairingStatus.NotAccepted);
            }
        }
        return new PairingOutcome(PairingStatus.Unreachable);
    }

    private sealed record Session(CancellationTokenSource Stop, Task<PairingOutcome> Outcome);
}
