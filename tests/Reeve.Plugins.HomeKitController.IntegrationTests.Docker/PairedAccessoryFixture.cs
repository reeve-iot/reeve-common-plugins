using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Plugins.HomeKitController.IntegrationTests;

public sealed class PairedAccessoryFixture : IAsyncLifetime
{
    internal const int ExpectedDevices = 19;

    private Exception? failure;

    public HapSimulatorFixture Simulator { get; } = new();

    internal HomeKitTestHost Host { get; } = new();

    public async ValueTask InitializeAsync()
    {
        await Simulator.InitializeAsync().ConfigureAwait(false);
        try
        {
            Simulator.SkipIfUnavailable();
        }
        catch (Exception)
        {
            return;
        }

        try
        {
            await Host.StartAsync(Simulator).ConfigureAwait(false);
            var result = await Host.PairAsync(HapSimulatorFixture.SetupCode).ConfigureAwait(false);
            if (result is not ConfigFlowResult.Finish)
            {
                throw new InvalidOperationException($"Pairing did not finish: {result}");
            }

            await Host.WaitUntilAsync(
                () => Host.Sink.CanonicalStateChanges.Select(change => change.DeviceSourceId).Distinct().Count() >= ExpectedDevices,
                "The first state of every device").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Host.DisposeAsync().ConfigureAwait(false);
        await Simulator.DisposeAsync().ConfigureAwait(false);
    }

    internal HomeKitTestHost Ready()
    {
        Simulator.SkipIfUnavailable();
        if (failure is not null)
        {
            throw new InvalidOperationException("The plugin did not pair with the simulator.", failure);
        }

        return Host;
    }
}
