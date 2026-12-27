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

internal sealed class PairingFlow(string host, int? companionPort, int airPlayPort) : IAsyncDisposable
{
    private readonly Lock gate = new();
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IPinPairing? running;

    public Task Ended => ended.Task;

    public string Host => host;

    public int AirPlayPort => airPlayPort;

    public string Name { get; private set; } = AppleTvSettings.DefaultName;

    public HapCredentials? CompanionCredentials { get; private set; }

    public async Task StartCompanionAsync(IAppleTvPairer pairer, CancellationToken cancellationToken)
    {
        await StopRunningAsync().ConfigureAwait(false);
        if (companionPort is null) (companionPort, Name) = await pairer.FindAsync(host, cancellationToken).ConfigureAwait(false);
        await ShowAsync(await pairer.StartCompanionAsync(host, companionPort.Value, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
    }

    public async Task StartAirPlayAsync(IAppleTvPairer pairer, CancellationToken cancellationToken)
    {
        await StopRunningAsync().ConfigureAwait(false);
        await ShowAsync(await pairer.StartAirPlayAsync(host, airPlayPort, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private async Task ShowAsync(IPinPairing pairing)
    {
        lock (gate)
        {
            if (!ended.Task.IsCompleted)
            {
                running = pairing;
                return;
            }
        }

        await pairing.DisposeAsync().ConfigureAwait(false);
        throw new AppleTvUnreachableException("The pairing took too long and was ended. Start again.");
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

    public async ValueTask DisposeAsync()
    {
        lock (gate) ended.TrySetResult();
        await StopRunningAsync().ConfigureAwait(false);
    }
}

internal sealed class PairingFlows
{
    private readonly ConcurrentDictionary<string, PairingFlow> flows = new(StringComparer.Ordinal);

    public TimeSpan Lifetime { get; init; } = TimeSpan.FromMinutes(10);

    public PairingFlow? Find(string flowId) => flows.GetValueOrDefault(flowId);

    public void Add(string flowId, PairingFlow flow)
    {
        flows[flowId] = flow;
        _ = ExpireAsync(flowId, flow);
    }

    private async Task ExpireAsync(string flowId, PairingFlow flow)
    {
        await flow.Ended.WaitAsync(Lifetime).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        flows.TryRemove(KeyValuePair.Create(flowId, flow));
        await flow.DisposeAsync().ConfigureAwait(false);
    }

    public async Task EndAsync(string flowId)
    {
        if (flows.TryRemove(flowId, out var flow)) await flow.DisposeAsync().ConfigureAwait(false);
    }
}
