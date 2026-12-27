using System.Collections.Concurrent;
using AppleTvControlLibrary.Auth;
using Reeve.Plugins.AppleTv.Links;

namespace Reeve.Plugins.AppleTv.Pairing;

internal interface IPinPairing : IAsyncDisposable
{
    Task<HapCredentials> FinishAsync(int pin, CancellationToken cancellationToken);
}

internal interface IAppleTvPairer
{
    Task<(int Port, string Name)> FindAsync(string host, CancellationToken cancellationToken);

    Task<IPinPairing> StartCompanionAsync(string host, int port, CancellationToken cancellationToken);

    Task<IPinPairing> StartAirPlayAsync(string host, int port, CancellationToken cancellationToken);
}

internal sealed class PairingFlow(string host, int companionPort, int airPlayPort, string name) : IAsyncDisposable
{
    private IPinPairing? running;

    public string Host => host;

    public int CompanionPort => companionPort;

    public int AirPlayPort => airPlayPort;

    public string Name => name;

    public HapCredentials? CompanionCredentials { get; private set; }

    public async Task StartCompanionAsync(IAppleTvPairer pairer, CancellationToken cancellationToken)
    {
        await StopRunningAsync().ConfigureAwait(false);
        running = await pairer.StartCompanionAsync(host, companionPort, cancellationToken).ConfigureAwait(false);
    }

    public async Task StartAirPlayAsync(IAppleTvPairer pairer, CancellationToken cancellationToken)
    {
        await StopRunningAsync().ConfigureAwait(false);
        running = await pairer.StartAirPlayAsync(host, airPlayPort, cancellationToken).ConfigureAwait(false);
    }

    public async Task<HapCredentials> FinishAsync(int pin, CancellationToken cancellationToken)
    {
        var pairing = running ?? throw new AppleTvUnreachableException("The Apple TV is not showing a PIN.");
        var credentials = await pairing.FinishAsync(pin, cancellationToken).ConfigureAwait(false);
        CompanionCredentials ??= credentials;
        return credentials;
    }

    private async Task StopRunningAsync()
    {
        if (Interlocked.Exchange(ref running, null) is { } pairing) await pairing.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() => await StopRunningAsync().ConfigureAwait(false);
}

internal sealed class PairingFlows
{
    private readonly ConcurrentDictionary<string, PairingFlow> flows = new(StringComparer.Ordinal);

    public PairingFlow? Find(string flowId) => flows.GetValueOrDefault(flowId);

    public void Add(string flowId, PairingFlow flow) => flows[flowId] = flow;

    public async Task EndAsync(string flowId)
    {
        if (flows.TryRemove(flowId, out var flow)) await flow.DisposeAsync().ConfigureAwait(false);
    }
}
