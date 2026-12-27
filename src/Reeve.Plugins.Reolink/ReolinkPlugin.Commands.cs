using System.Globalization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.Reolink.Api;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.Reolink;

public sealed partial class ReolinkPlugin
{
    private const int Accepted = 200;
    private const string NotRunning = "The Reolink plugin is not running, so nothing was sent.";

    public Task SendDeviceCommandAsync(
        string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        throw new InvalidOperationException(
            $"Reolink device {deviceSourceId} takes canonical commands only, so command {commandName} was not sent.");

    public async Task SendDeviceCommandAsync(
        string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        if (!_started || _api is not { } api)
        {
            throw new InvalidOperationException(NotRunning);
        }

        if (Parse(deviceSourceId) is not var (device, index, siren))
        {
            throw new ArgumentException($"This plugin does not own {deviceSourceId}.");
        }

        if (_leader)
        {
            await _work.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!_started)
                {
                    throw new InvalidOperationException(NotRunning);
                }

                if (_leader)
                {
                    await ExecuteAsync(api, device, index, siren, command, cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            finally
            {
                _work.Release();
            }
        }

        if (_ownership is null)
        {
            throw new InvalidOperationException("The Reolink plugin is still starting, so nothing was sent. Send the command again.");
        }

        await HolderCommand.SendAsync(
            ct => _ownership.SendDeviceCommandToHolderAsync(LeaseResourceId, deviceSourceId, command, ct),
            "the Reolink device", "the command", cancellationToken).ConfigureAwait(false);
    }

    private async Task ExecuteAsync(
        ReolinkApiClient api, string device, int index, bool siren, DeviceCommand command, CancellationToken cancellationToken)
    {
        if (_hostState is not null && device != _device)
        {
            _strangers[siren ? ReolinkCanonical.SirenSourceId(_instanceId, device, index) : ReolinkCanonical.CameraSourceId(_instanceId, device, index)] = true;
            throw new InvalidOperationException(
                $"This belongs to the device with the MAC address {device}, and another one answers at its address, so nothing was sent.");
        }

        var channel = _hostState?.Channels.FirstOrDefault(c => c.Index == index && c.Online)
            ?? throw new InvalidOperationException(
                $"Channel {index} of the Reolink device is not reachable right now, so nothing was sent.");
        if (channel.DayNight is not null && command.Values.Any(value => value.Key == ReolinkCanonical.NightVisionKey))
        {
            channel = await WithCurrentIspAsync(api, channel, cancellationToken).ConfigureAwait(false);
        }

        var translation = siren
            ? ReolinkCommands.ForSiren(channel, command)
            : ReolinkCommands.ForCamera(channel, command);
        if (translation.Requests.Count == 0)
        {
            return;
        }

        var replies = await DeliverAsync(api, translation, index, cancellationToken).ConfigureAwait(false);
        if (replies.FirstOrDefault(reply => !reply.Succeeded || reply.ResponseCode != Accepted) is { } refused)
        {
            _describeNow = true;
            throw new InvalidOperationException(Refusal(refused));
        }

        if (translation.Siren is { } sounding)
        {
            _sirens[index] = sounding;
        }

        await PublishStateAsync(Replace(translation.Expected), cancellationToken).ConfigureAwait(false);
    }

    private async Task<ReolinkChannel> WithCurrentIspAsync(
        ReolinkApiClient api, ReolinkChannel channel, CancellationToken cancellationToken)
    {
        try
        {
            return await ReolinkReader.WithCurrentIspAsync(api, channel, cancellationToken).ConfigureAwait(false);
        }
        catch (ReolinkApiException ex)
        {
            _describeNow = true;
            throw NothingSent(ex);
        }
    }

    private async Task<IReadOnlyList<ReolinkReply>> DeliverAsync(
        ReolinkApiClient api, ReolinkTranslation translation, int index, CancellationToken cancellationToken)
    {
        try
        {
            return await api.SendAsync(translation.Requests, cancellationToken).ConfigureAwait(false);
        }
        catch (ReolinkUnansweredException ex)
        {
            ForgetOutcome(translation, index);
            throw new TimeoutException(
                $"The Reolink device did not confirm the command: {ex.Message}. It may have been executed.", ex);
        }
        catch (OperationCanceledException)
        {
            ForgetOutcome(translation, index);
            throw;
        }
        catch (ReolinkApiException ex)
        {
            _describeNow = true;
            throw NothingSent(ex);
        }
    }

    private void ForgetOutcome(ReolinkTranslation translation, int index)
    {
        _describeNow = true;
        if (translation.Siren is not null)
        {
            _sirens.Remove(index);
        }
    }

    private static InvalidOperationException NothingSent(ReolinkApiException ex) =>
        new($"The command was not sent to the Reolink device: {ex.Message}.", ex);

    private static string Refusal(ReolinkReply refused)
    {
        var code = refused.ResponseCode?.ToString(CultureInfo.InvariantCulture) ?? "none";
        var detail = refused.Detail is null ? string.Empty : $" ({refused.Detail})";
        return $"The Reolink device refused {refused.Command} with response code {code}{detail}.";
    }
}
