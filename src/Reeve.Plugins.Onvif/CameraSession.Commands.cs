using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.Onvif.Camera;
using Reeve.Plugins.Shared.Onvif;

namespace Reeve.Plugins.Onvif;

internal sealed partial class CameraSession
{
    private (double X, double Y)? _aim;

    public async Task ExecuteAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        CameraDescription? camera;
        lock (_gate)
        {
            camera = _online ? _camera : null;
        }

        if (camera is null)
        {
            throw new InvalidOperationException("The camera is not reachable right now, so nothing was sent.");
        }

        if (command.Values.Count == 0)
        {
            throw new ArgumentException("The command carries no value.");
        }

        if (deviceSourceId == OnvifCanonical.CameraId(instance))
        {
            await MoveAsync(camera, command, cancellationToken).ConfigureAwait(false);
            return;
        }

        var relay = camera.Relays.FirstOrDefault(r => OnvifCanonical.RelayId(instance, r.Token) == deviceSourceId)
            ?? throw new NotSupportedException($"{deviceSourceId} takes no commands.");
        await SwitchAsync(relay, command, cancellationToken).ConfigureAwait(false);
    }

    private async Task SwitchAsync(RelayOutput relay, DeviceCommand command, CancellationToken cancellationToken)
    {
        if (command.Values is not [{ Key: OnvifCanonical.RelayKey } value])
        {
            throw new NotSupportedException($"A relay output takes {OnvifCanonical.RelayKey} only.");
        }

        var active = value.BoolValue ?? throw new ArgumentException($"{value.Key} needs on or off, and the command carried neither.");
        await SendAsync(client.SetRelayAsync(relay.Token, active, cancellationToken)).ConfigureAwait(false);
        lock (_gate)
        {
            _commandedRelays[relay.Token] = (active,
                relay.ReturnsByItself && relay.Delay > TimeSpan.Zero ? clock.GetUtcNow() + relay.Delay : null);
        }

        _publish.Give();
    }

    private async Task MoveAsync(CameraDescription camera, DeviceCommand command, CancellationToken cancellationToken)
    {
        var move = PtzMove.Read(command, camera.Ptz);
        var service = camera.Services.Ptz!;
        var profile = camera.Ptz!.ProfileToken;
        if (move.Preset is { } preset)
        {
            await SendAsync(client.GoToPresetAsync(service, profile, preset, cancellationToken)).ConfigureAwait(false);
            Moved(null);
            return;
        }

        var aim = await AimAsync(service, profile, move, cancellationToken).ConfigureAwait(false);
        await SendAsync(client.MoveAsync(service, profile, aim, move.Zoom, cancellationToken)).ConfigureAwait(false);
        Moved(aim);
    }

    private async Task<(double X, double Y)?> AimAsync(
        Uri service, string profile, PtzMove move, CancellationToken cancellationToken)
    {
        if (move is { X: null, Y: null })
        {
            return null;
        }

        if (move is { X: { } x, Y: { } y })
        {
            return (x, y);
        }

        PtzPosition now;
        try
        {
            now = await client.GetPositionAsync(service, profile, cancellationToken).ConfigureAwait(false);
        }
        catch (OnvifException ex)
        {
            throw new InvalidOperationException($"The command was not sent, because the camera did not say where it points: {ex.Message}.", ex);
        }

        (double X, double Y)? heading;
        lock (_gate)
        {
            heading = now.Moving is true ? _aim : null;
        }

        var (heldX, heldY) = (move.X ?? heading?.X ?? now.PanTilt.X, move.Y ?? heading?.Y ?? now.PanTilt.Y);
        return heldX is { } aimX && heldY is { } aimY
            ? (aimX, aimY)
            : throw new InvalidOperationException(
                "The command was not sent, because the camera did not say where it points and the axis the command leaves alone could not be held.");
    }

    private void Moved((double X, double Y)? aim)
    {
        lock (_gate)
        {
            _aim = aim;
        }

        _moved.Give();
    }

    private async Task SendAsync(Task call)
    {
        try
        {
            await call.ConfigureAwait(false);
        }
        catch (OnvifUnansweredException ex) when (ex.MayHaveRun)
        {
            _describe.Give();
            throw new TimeoutException($"The camera did not confirm the command: {ex.Message}. It may have been executed.", ex);
        }
        catch (OnvifException ex)
        {
            _describe.Give();
            throw new InvalidOperationException($"The camera did not take the command: {ex.Message}.", ex);
        }
    }

    private async Task FollowMovesAsync(CancellationToken live)
    {
        while (!live.IsCancellationRequested)
        {
            await _moved.WaitAsync(live).ConfigureAwait(false);
            try
            {
                await FollowMoveAsync(live).ConfigureAwait(false);
            }
            catch (Exception ex) when (!live.IsCancellationRequested)
            {
                LogEventDetail(logger, "Stopped following a move of the camera", ex.Message);
            }
        }
    }

    private async Task FollowMoveAsync(CancellationToken live)
    {
        PtzPosition? before = null;
        for (var poll = 0; poll < timings.FollowLimit; poll++)
        {
            await Task.Delay(timings.Follow, clock, live).ConfigureAwait(false);
            if (_moved.Take())
            {
                (poll, before) = (0, null);
            }

            if (PositionSource() is not var (service, profile))
            {
                return;
            }

            var position = await client.GetPositionAsync(service, profile, live).ConfigureAwait(false);
            lock (_gate)
            {
                _camera = _camera! with { Position = position };
            }

            _publish.Give();
            if (poll > 0 && (position.Moving is { } moving ? !moving : before == position))
            {
                lock (_gate)
                {
                    _aim = null;
                }

                return;
            }

            before = position;
        }
    }

    private (Uri Service, string Profile)? PositionSource()
    {
        lock (_gate)
        {
            return _online && _camera is { Services.Ptz: { } service, Ptz: { HasPosition: true } ptz } ? (service, ptz.ProfileToken) : null;
        }
    }
}
