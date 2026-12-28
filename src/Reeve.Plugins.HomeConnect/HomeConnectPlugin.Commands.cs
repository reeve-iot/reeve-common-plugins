using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.HomeConnect.Devices;
using Reeve.Plugins.HomeConnect.Protocol;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.HomeConnect;

public sealed partial class HomeConnectPlugin
{
    public bool SupportsTypedCommands => true;

    public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
        => SendAsync(deviceSourceId, "the command",
            snapshot => ApplianceCommands.Translate(snapshot, deviceSourceId, command),
            token => _ownership!.SendDeviceCommandToHolderAsync(LeaseResource, deviceSourceId, command, token), cancellationToken);

    public Task SendDeviceCommandAsync(
        string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
        => SendAsync(deviceSourceId, ApplianceCommands.Quoted(commandName),
            snapshot => ApplianceCommands.TranslateRaw(snapshot, commandName, payloadJson),
            token => _ownership!.SendDeviceCommandToHolderAsync(LeaseResource, deviceSourceId, commandName, payloadJson, token),
            cancellationToken);

    private async Task SendAsync(
        string sourceId, string command, Func<ApplianceSnapshot, IReadOnlyList<ApplianceRequest>> translate,
        Func<CancellationToken, Task> forward, CancellationToken cancellationToken)
    {
        var status = _link.Status;
        if (status == LinkStatus.Standby)
        {
            await HolderCommand.SendAsync(forward, "the connection to Home Connect", command, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (status != LinkStatus.Connected || _api is not { } api)
        {
            throw new InvalidOperationException($"There is no connection to Home Connect, so nothing was sent: {RefusalText.Clean(GetHealth().Message, 300)}");
        }

        var snapshot = Find(sourceId) ?? throw new InvalidOperationException(
            $"{ApplianceCommands.Quoted(sourceId)} is not an appliance this Home Connect instance has read, so nothing was sent.");
        var requests = translate(snapshot);
        for (var sent = 0; sent < requests.Count; sent++)
        {
            var request = requests[sent];
            try
            {
                await api.WriteAsync(request.Method, request.Route, request.Data, cancellationToken).ConfigureAwait(false);
            }
            catch (HomeConnectException ex) when (sent > 0)
            {
                throw new TimeoutException($"{ex.Message} The first {sent} of {requests.Count} steps were already carried out.", ex);
            }
            catch (HomeConnectException ex) when (ex.Failure == HomeConnectFailure.Unclear)
            {
                throw new TimeoutException($"{ex.Message} The appliance may have carried out the command.", ex);
            }
            catch (HomeConnectException ex)
            {
                throw new InvalidOperationException($"{HomeConnectJson.Sentence(ex.Message)} The command was not carried out.", ex);
            }
        }
    }

    private ApplianceSnapshot? Find(string sourceId)
    {
        var separator = sourceId.IndexOf(':', StringComparison.Ordinal);
        return _appliances.GetValueOrDefault(separator < 0 ? sourceId : sourceId[..separator]) is { IsRead: true } snapshot
            ? snapshot
            : null;
    }
}
