using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.UniFiProtect.Protocol;

namespace Reeve.Plugins.UniFiProtect;

public sealed partial class UniFiProtectPlugin
{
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
        try
        {
            await api.PatchAsync(device.Kind, device.Id, change, cancellationToken).ConfigureAwait(false);
        }
        catch (ProtectApiException ex) when (ex.InnerException is OperationCanceledException)
        {
            throw new TimeoutException($"{ex.Message} The console may have carried it out.", ex);
        }
    }
}
