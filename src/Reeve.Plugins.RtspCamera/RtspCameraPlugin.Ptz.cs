using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.RtspCamera.Onvif;
using Reeve.Plugins.Shared.Onvif;

namespace Reeve.Plugins.RtspCamera;

public sealed partial class RtspCameraPlugin
{
    private static readonly TimeSpan PtzTimeout = TimeSpan.FromSeconds(5);

    private volatile OnvifPtzClient? _ptz;

    private volatile PtzRange? _ptzRange;

    private volatile PtzStatus? _ptzStatus;

    private volatile string? _ptzUnavailable;

    private volatile string? _ptzProblem;

    private volatile bool _ptzAsked;

    private CancellationTokenSource? _followCts;

    private volatile Aim? _aim;

    private sealed record Aim(double X, double Y);

    public TimeSpan PtzFollowInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    public int PtzFollowLimit { get; init; } = 60;

    public bool SupportsTypedCommands => CameraConfiguration.HasOnvif(_config);

    private PtzStatus? PublishedPtz => _ptzRange is null ? null : _ptzStatus ?? new PtzStatus(null, null, null);

    private bool PtzUnasked => _ptz is not null && !_ptzAsked;

    private void SetUpPtz(CameraConfiguration camera)
    {
        (_ptz, _ptzRange, _ptzStatus, _ptzUnavailable, _ptzProblem, _ptzAsked) = (null, null, null, null, null, false);
        if (camera.Onvif is not { } onvif)
        {
            return;
        }

        var egress = _host.TryGet<IHttpEgress>();
        if (egress is null)
        {
            _ptzUnavailable = "this plugin is not granted outbound HTTP (http.outbound), so it cannot reach "
                            + $"the camera's ONVIF service at {onvif}";
            _host.Logger.LogWarning("Pan and tilt are off for {CameraName}: {Reason}.", camera.CameraName, _ptzUnavailable);
            return;
        }

        _ptzProblem = $"the camera's ONVIF service at {onvif} has not been asked yet";
        var http = egress.CreateHttpClient(new PluginHttpClientOptions { Timeout = PtzTimeout });
        _ptz = new OnvifPtzClient(http, onvif, UtcNow);
    }

    private async Task<bool> RefreshPtzAsync(CancellationToken cancellationToken)
    {
        if (_ptz is not { } ptz)
        {
            return false;
        }

        var learnt = false;
        try
        {
            if (_ptzRange is null)
            {
                if (await ptz.DescribeAsync(cancellationToken).ConfigureAwait(false) is not { } range)
                {
                    _ptzProblem = "the camera offers no absolute pan and tilt position over ONVIF "
                                + "(PositionGenericSpace), so there is nothing for the pad to aim at";
                    return false;
                }

                (_ptzRange, _ptzProblem, learnt) = (range, null, true);
                LogPanTiltOn(_host.Logger, _camera?.CameraName);
            }

            _ptzStatus = await ptz.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OnvifException ex)
        {
            if (_ptzRange is null)
            {
                _ptzProblem = ex.Message;
            }

            _ptzStatus = null;
            LogPanTiltReadFailed(_host.Logger, ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_ptz, ptz))
            {
                _ptzAsked = true;
            }
        }

        return learnt;
    }

    public async Task SendDeviceCommandAsync(
        string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        if (!string.Equals(deviceSourceId, _sourceId, StringComparison.Ordinal))
        {
            throw new ArgumentException($"This plugin owns {_sourceId ?? "no camera yet"}, not {deviceSourceId}.");
        }

        if (Volatile.Read(ref _loopTask) is null)
        {
            throw new InvalidOperationException("This camera's plugin is stopped, so nothing was sent.");
        }

        var ptz = _ptz ?? throw new InvalidOperationException(
            "Pan and tilt are off for this camera: " + (_ptzUnavailable ?? "it has no ONVIF address configured") + ".");
        var range = _ptzRange ?? throw new InvalidOperationException(
            "Pan and tilt are not available for this camera: " + (_ptzProblem ?? "it has not answered yet") + ".");

        var (x, y) = PtzAxes.Target(command, range);
        if (x is null || y is null)
        {
            var now = await ptz.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            var held = now.Moving is true && _aim is { } aim ? (aim.X, aim.Y) : (now.X, now.Y);
            (x, y) = (x ?? held.Item1, y ?? held.Item2);
            if (x is null || y is null)
            {
                throw new OnvifException("the camera did not say where it points, so the axis this command "
                                       + "leaves alone cannot be held in place");
            }
        }

        try
        {
            await ptz.AbsoluteMoveAsync(x.Value, y.Value, cancellationToken).ConfigureAwait(false);
            _aim = new Aim(x.Value, y.Value);
        }
        catch (OnvifException ex)
        {
            _host.Logger.LogWarning("The camera did not move: {Reason}.", ex.Message);
            throw;
        }

        FollowMove(ptz);
    }

    private void FollowMove(OnvifPtzClient ptz)
    {
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _followCts, cts)?.Cancel();
        var token = cts.Token;
        var aim = _aim;

        _ = Task.Run(() => FollowMoveAsync(ptz, aim, token), CancellationToken.None);
    }

    private async Task FollowMoveAsync(OnvifPtzClient ptz, Aim? aim, CancellationToken token)
    {
        PtzStatus? previous = null;
        for (var poll = 0; poll < PtzFollowLimit && !token.IsCancellationRequested; poll++)
        {
            try
            {
                await Delay(PtzFollowInterval, token).ConfigureAwait(false);
                var status = await ptz.GetStatusAsync(token).ConfigureAwait(false);
                _ptzStatus = status;
                await PublishCanonicalAsync(token).ConfigureAwait(false);

                if (poll > 0 && HasStopped(status, previous))
                {
                    Interlocked.CompareExchange(ref _aim, null, aim);
                    return;
                }

                previous = status;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                LogMoveFollowStopped(_host.Logger, ex.Message);
                return;
            }
        }
    }

    private static bool HasStopped(PtzStatus status, PtzStatus? previous) =>
        status.Moving is { } moving
            ? !moving
            : previous is not null && (previous.X, previous.Y) == (status.X, status.Y);

    private void StopFollowingMove() => Interlocked.Exchange(ref _followCts, null)?.Cancel();

    [LoggerMessage(Level = LogLevel.Information, Message = "Pan and tilt are on for {CameraName}.")]
    private static partial void LogPanTiltOn(ILogger logger, string? cameraName);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Could not read the camera's pan and tilt: {Reason}")]
    private static partial void LogPanTiltReadFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Stopped following the camera's move: {Reason}")]
    private static partial void LogMoveFollowStopped(ILogger logger, string reason);
}
