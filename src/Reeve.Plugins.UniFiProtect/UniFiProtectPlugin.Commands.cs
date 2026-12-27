using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.UniFiProtect.Protocol;

namespace Reeve.Plugins.UniFiProtect;

public sealed partial class UniFiProtectPlugin
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _lightTurns = new(StringComparer.Ordinal);

    public bool SupportsTypedCommands => true;

    public Task SendDeviceCommandAsync(
        string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        throw new InvalidOperationException(
            $"UniFi Protect device {deviceSourceId} takes canonical commands only, so command {commandName} was not sent.");

    public async Task SendDeviceCommandAsync(
        string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        var api = _api ?? throw new InvalidOperationException(
            "This UniFi Protect instance cannot reach its console (" + (GetHealth().Message ?? "it is stopped")
          + "), so nothing was sent.");
        var device = ProtectDeviceRef.FromSourceId(deviceSourceId) ?? throw new ArgumentException(
            $"{deviceSourceId} is not a device of this UniFi Protect console, so nothing was sent.");

        var change = ProtectCommands.ToPatch(device.Kind, command);
        if (device.Kind != ProtectDeviceKind.Light)
        {
            await WriteAsync(api, device, change, cancellationToken).ConfigureAwait(false);
            return;
        }

        var turn = _lightTurns.GetOrAdd(device.Id, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(_api, api))
            {
                throw new InvalidOperationException(
                    $"The plugin was stopped before the command for light {device.Id} had its turn, so the command was not sent.");
            }

            if (ProtectCommands.ChangesLightLevel(change))
            {
                ProtectCommands.CompleteLightSettings(
                    change, await ReadLightAsync(api, device, cancellationToken).ConfigureAwait(false));
            }

            await WriteAsync(api, device, change, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            turn.Release();
        }
    }

    private static async Task<JsonObject> ReadLightAsync(
        ProtectApiClient api, ProtectDeviceRef light, CancellationToken cancellationToken)
    {
        try
        {
            return await api.GetAsync(light.Kind, light.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (ProtectApiException ex)
        {
            throw new ProtectApiException($"{ex.Message} The new brightness was not sent.", ex);
        }
    }

    private static async Task WriteAsync(
        ProtectApiClient api, ProtectDeviceRef device, JsonObject change, CancellationToken cancellationToken)
    {
        try
        {
            await api.PatchAsync(device.Kind, device.Id, change, cancellationToken).ConfigureAwait(false);
        }
        catch (ProtectApiException ex) when (ex.MayHaveRun)
        {
            throw new TimeoutException($"{ex.Message} The console may have carried it out.", ex);
        }
    }
}
