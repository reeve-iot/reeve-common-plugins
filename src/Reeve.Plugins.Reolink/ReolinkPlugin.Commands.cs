using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.Reolink.Api;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.Reolink;

public sealed partial class ReolinkPlugin
{
    private const int Accepted = 200;

    public Task SendDeviceCommandAsync(
        string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        throw new InvalidOperationException(
            $"Reolink device {deviceSourceId} takes canonical commands only, so command {commandName} was not sent.");

    public async Task SendDeviceCommandAsync(
        string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        if (!_started || _api is not { } api)
        {
            throw new InvalidOperationException("The Reolink plugin is not running, so nothing was sent.");
        }

        if (Parse(deviceSourceId) is not var (index, siren))
        {
            throw new ArgumentException($"This plugin does not own {deviceSourceId}.");
        }

        if (!_leader)
        {
            if (_ownership is null)
            {
                throw new InvalidOperationException("The Reolink plugin is still starting, so nothing was sent. Send the command again.");
            }

            await HolderCommand.SendAsync(
                ct => _ownership.SendDeviceCommandToHolderAsync(LeaseResourceId, deviceSourceId, command, ct),
                "the Reolink device", "the command", cancellationToken).ConfigureAwait(false);
            return;
        }

        await _work.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var channel = _hostState?.Channels.FirstOrDefault(c => c.Index == index && c.Online)
                ?? throw new InvalidOperationException(
                    $"Channel {index} of the Reolink device is not reachable right now, so nothing was sent.");
            var translation = siren
                ? ReolinkCommands.ForSiren(channel, command)
                : ReolinkCommands.ForCamera(channel, command);
            if (translation.Requests.Count == 0)
            {
                return;
            }

            var replies = await api.SendAsync(translation.Requests, cancellationToken).ConfigureAwait(false);
            if (replies.FirstOrDefault(reply => !reply.Succeeded || reply.ResponseCode != Accepted) is { } refused)
            {
                throw new InvalidOperationException(
                    $"The Reolink device refused {refused.Command} with response code "
                  + $"{refused.ResponseCode?.ToString() ?? "none"}{(refused.Detail is null ? string.Empty : $" ({refused.Detail})")}.");
            }

            if (translation.Siren is { } sounding)
            {
                _sirens[index] = sounding;
            }

            await PublishStateAsync(Replace(translation.Expected), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _work.Release();
        }
    }
}
