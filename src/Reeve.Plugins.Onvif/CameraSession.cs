using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Onvif.Camera;
using Reeve.Plugins.Onvif.Events;
using Reeve.Plugins.Shared.Onvif;

namespace Reeve.Plugins.Onvif;

internal sealed partial class CameraSession(
    Guid instance, string? wantedProfile, OnvifCameraClient client, CameraMemory memory, CameraMedia media, SignInPause signIn, IDeviceEventSink sink, ILogger logger, TimeProvider clock,
    OnvifTimings timings)
{
    private const int MostWaitingEvents = 256;
    private const int MostUnansweredQuestions = 2;

    private readonly CameraReader _reader = new(client, wantedProfile);
    private readonly Lock _gate = new();
    private readonly SignalBoard _board = new();
    private readonly Dictionary<string, (bool Active, DateTimeOffset? Until)> _commandedRelays = new(StringComparer.Ordinal);
    private readonly Queue<DeviceEventOccurredEvent> _waiting = new();

    private readonly Nudge _describe = new();
    private readonly Nudge _broken = new();
    private readonly Nudge _subscribe = new();
    private readonly Nudge _publish = new();
    private readonly Nudge _moved = new();

    private CameraDescription? _camera;
    private bool _online;
    private bool _unproven;
    private bool _settled;
    private bool _pulled;
    private DateTimeOffset _answersUntil;
    private DateTimeOffset _settleBy;
    private string? _problem;
    private string? _readingProblem;
    private bool _signInRefused;
    private int _eventRefusals;
    private bool _eventsAwaitDescription;
    private EventSubscription? _refusedSubscription;
    private string? _eventsProblem;
    private string? _publishProblem;

    public async Task RunAsync(IPluginConnectionLease? lease, CancellationToken cancellationToken)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var live = session.Token;
        Task[] workers =
        [
            WatchCameraAsync(live), WatchEventsAsync(live), FollowMovesAsync(live), BeatAsync(live), PublishAsync(live),
            ProbeLeaseAsync(lease, live),
        ];
        try
        {
            var first = await Task.WhenAny(workers).ConfigureAwait(false);
            if (first.IsFaulted)
            {
                await first.ConfigureAwait(false);
            }
        }
        finally
        {
            await session.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(workers).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public void Resync()
    {
        lock (_gate)
        {
            _republish = true;
        }

        _describe.Give();
        _publish.Give();
    }

    public PluginHealthReport GetHealth(DateTimeOffset now)
    {
        lock (_gate)
        {
            if ((_problem ?? _publishProblem) is { } problem)
            {
                return new PluginHealthReport(PluginHealthStatus.Degraded, problem, now);
            }

            if (_camera is not { } camera)
            {
                return new PluginHealthReport(PluginHealthStatus.Unknown, "Connecting to the camera.", now);
            }

            var notices = Notices(camera);
            return notices.Count > 0
                ? new PluginHealthReport(PluginHealthStatus.Degraded, string.Join(" ", notices), now)
                : new PluginHealthReport(PluginHealthStatus.Healthy,
                    $"Connected to {OnvifCanonical.Name(camera.Information)}, profile {camera.Video!.Label}. {ProfileList(camera)}", now);
        }
    }

    private List<string> Notices(CameraDescription camera)
    {
        var notices = new List<string>();
        if (camera.Video is null)
        {
            notices.Add(camera.Profiles.Count == 0
                ? "The camera has no picture in Reeve, because it lists no media profile."
                : $"The camera has no picture in Reeve, because it has no profile named '{wantedProfile}'. {ProfileList(camera)}");
        }

        if (_readingProblem is { } reading)
        {
            notices.Add($"The camera reports its events and fails to tell its settings, so the last known ones are kept: {reading}.");
        }

        if (_unproven)
        {
            notices.Add("The camera no longer tells its serial number, so Reeve cannot tell whether it is still the same camera. Its devices "
                + "go on working; restart the camera, or run the action 'Use the camera at this address now' if it is the right one.");
        }

        if (_eventsProblem is { } events)
        {
            notices.Add($"The camera reports no events: {events}.");
        }

        if (camera.Unread.Count > 0)
        {
            notices.Add($"The camera did not tell {string.Join(", ", camera.Unread)}.");
        }

        return notices;
    }

    private static string ProfileList(CameraDescription camera) =>
        $"Its profiles: {string.Join(", ", camera.Profiles.Select(p => p.Name))}.";

    private async Task WatchCameraAsync(CancellationToken live)
    {
        while (!live.IsCancellationRequested)
        {
            var (pause, hurry) = await DescribeAsync(live).ConfigureAwait(false);
            _publish.Give();
            if (hurry is not null)
            {
                await hurry.WaitAsync(pause, clock, live).ConfigureAwait(false);
            }
            else
            {
                await Task.Delay(pause, clock, live).ConfigureAwait(false);
            }
        }
    }

    private async Task<(TimeSpan Pause, Nudge? Hurry)> DescribeAsync(CancellationToken live)
    {
        _broken.Take();
        if (signIn.DescriptionLeft is var left && left > TimeSpan.Zero)
        {
            Lose("The camera refused the sign-in a short while ago. Check the user name and the password.");
            return (left, null);
        }

        try
        {
            CameraDescription? before;
            lock (_gate)
            {
                before = _camera;
            }

            var camera = await _reader.DescribeAsync(
                before, await memory.GetProfileAsync(live).ConfigureAwait(false), live).ConfigureAwait(false);
            signIn.AcceptedDescription();
            var match = await memory.MatchAsync(camera.Information, live).ConfigureAwait(false);
            if (match == CameraMatch.Another)
            {
                media.Forget();
                Lose($"Another camera answers at this address: {OnvifCanonical.Name(camera.Information)}. Correct the address, or "
                    + (memory.Lasts ? "run the action 'Use the camera at this address now'." : "save the configuration again to use it."));
                return (timings.Retry, _describe);
            }

            if (wantedProfile is null)
            {
                await memory.ChooseAsync(camera.Video?.Token, live).ConfigureAwait(false);
            }

            Accept(camera, match);
            media.Learn(camera);
            return (camera.Incomplete ? timings.Retry : timings.Describe, _describe);
        }
        catch (OnvifAccessException ex)
        {
            var isListening = KeepWhileListening(ex.Message, signInRefused: true);
            var pause = signIn.RefusedDescription(isListening);
            if (!isListening)
            {
                Lose(RefusedSignIn(ex.Message));
            }

            return (pause, isListening && !signIn.IsDescriptionRefused ? _broken : null);
        }
        catch (OnvifException ex)
        {
            if (!KeepWhileListening(ex.Message))
            {
                Lose($"The camera is not reachable: {ex.Message}.");
            }

            return (timings.Retry, _describe);
        }
        catch (Exception ex) when (!live.IsCancellationRequested)
        {
            LogUnexpected(logger, ex, "reading the camera");
            Lose($"Reading the camera failed unexpectedly ({ex.GetType().Name}); the log has the reason.");
            return (timings.Retry, _describe);
        }
    }

    private static string RefusedSignIn(string reason) =>
        $"The camera refuses the sign-in: {reason}. Check the user name and the password.";

    private bool KeepWhileListening(string reason, bool signInRefused = false)
    {
        lock (_gate)
        {
            if (!_online || !_pulled)
            {
                return false;
            }

            (_readingProblem, _signInRefused) = (reason, signInRefused);
            return true;
        }
    }

    private void Accept(CameraDescription camera, CameraMatch match)
    {
        bool returned;
        bool eventsWaited;
        lock (_gate)
        {
            (returned, eventsWaited) = (!_online, _eventsAwaitDescription);
            _eventsAwaitDescription = false;
            if (_camera is null)
            {
                _settleBy = clock.GetUtcNow() + timings.Settle;
            }

            (_camera, _online, _problem, _unproven) = (camera, true, null, match == CameraMatch.Unproven);
            (_readingProblem, _signInRefused) = (null, false);
        }

        if (returned)
        {
            var name = OnvifCanonical.Name(camera.Information);
            LogReachable(logger, name, client.ClockOffset);
        }

        if (returned || eventsWaited)
        {
            _subscribe.Give();
        }
    }

    private void Lose(string problem)
    {
        bool isNew;
        lock (_gate)
        {
            isNew = _problem != problem;
            (_online, _problem) = (false, problem);
        }

        if (isNew)
        {
            LogLost(logger, problem);
        }
    }

    private async Task WatchEventsAsync(CancellationToken live)
    {
        while (!live.IsCancellationRequested)
        {
            if (EventService() is not { } service)
            {
                await _subscribe.WaitAsync(timings.Describe, clock, live).ConfigureAwait(false);
                continue;
            }

            var pause = await FollowEventsUntilLostAsync(service, live).ConfigureAwait(false);
            _publish.Give();
            await Task.Delay(pause, clock, live).ConfigureAwait(false);
            if (DoEventsAwaitDescription())
            {
                _describe.Give();
            }
        }
    }

    private bool DoEventsAwaitDescription()
    {
        lock (_gate)
        {
            return _eventsAwaitDescription;
        }
    }

    private async Task<TimeSpan> FollowEventsUntilLostAsync(Uri service, CancellationToken live)
    {
        var started = clock.GetTimestamp();
        try
        {
            await FollowEventsAsync(service, live).ConfigureAwait(false);
            return timings.Retry;
        }
        catch (OnvifAccessException ex)
        {
            _eventRefusals = HasLasted(started) ? 1 : _eventRefusals + 1;
            LoseEvents(ex.Message, awaitDescription: true);
            LoseWhenRefused();
            return _eventRefusals > 1 ? timings.RefusedSignIn : timings.Retry;
        }
        catch (OnvifException ex)
        {
            var lasted = HasLasted(started);
            LoseEvents(ex.Message, lasted);
            if (ex is OnvifUnansweredException)
            {
                LoseWhenRefused();
                _broken.Give();
            }

            if (lasted || ex is OnvifUnansweredException)
            {
                _describe.Give();
            }

            return lasted ? timings.QuickRetry : timings.Retry;
        }
        catch (Exception ex) when (!live.IsCancellationRequested)
        {
            LogUnexpected(logger, ex, "reading events");
            LoseEvents($"reading them failed unexpectedly ({ex.GetType().Name}); the log has the reason");
            return timings.Retry;
        }
    }

    private bool HasLasted(long started) => _pulled && clock.GetElapsedTime(started) > timings.Retry;

    private Uri? EventService()
    {
        lock (_gate)
        {
            if (_camera is null || !_online || _eventsAwaitDescription)
            {
                return null;
            }

            if (_camera.Services.Events is null)
            {
                _settled = true;
                _publish.Give();
            }

            return _camera.Services.Events;
        }
    }

    private void LoseEvents(string reason, bool lasted = false, bool awaitDescription = false)
    {
        lock (_gate)
        {
            _eventsAwaitDescription = awaitDescription;
            _board.Forget();
            _settled = true;
            _pulled = false;
            _eventsProblem = lasted ? null : reason;
        }

        LogEventsLost(logger, reason);
    }

    private void LoseWhenRefused()
    {
        string? refused;
        lock (_gate)
        {
            refused = _signInRefused && signIn.IsDescriptionRefused ? _readingProblem : null;
        }

        if (refused is not null)
        {
            Lose(RefusedSignIn(refused));
        }
    }

    private async Task FollowEventsAsync(Uri service, CancellationToken live)
    {
        if (_refusedSubscription is { } refused)
        {
            _refusedSubscription = null;
            await ReleaseAsync(refused).ConfigureAwait(false);
        }

        try
        {
            var announced = await EventSubscription.ReadAnnouncedAsync(client, service, live).ConfigureAwait(false);
            lock (_gate)
            {
                _board.Offer(announced);
            }
        }
        catch (OnvifException ex)
        {
            LogEventDetail(logger, "The camera does not list its events", ex.Message);
        }

        var subscription = await EventSubscription.CreateAsync(client, service, clock, live).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                _board.Forget();
                _settled = false;
                _settleBy = clock.GetUtcNow() + timings.Settle;
            }

            await AskForStatesAsync(subscription, live).ConfigureAwait(false);
            await PullAsync(subscription, live).ConfigureAwait(false);
        }
        catch (OnvifAccessException)
        {
            _refusedSubscription = subscription;
            throw;
        }
        finally
        {
            if (_refusedSubscription is null)
            {
                await ReleaseAsync(subscription).ConfigureAwait(false);
            }
        }
    }

    private async Task ReleaseAsync(EventSubscription subscription)
    {
        using var limit = new CancellationTokenSource(timings.Farewell);
        await QuietlyAsync(subscription.CancelAsync(limit.Token), "The subscription was not released").ConfigureAwait(false);
    }

    private async Task PullAsync(EventSubscription subscription, CancellationToken live)
    {
        const int FirstPulls = 3;
        var confirmed = clock.GetTimestamp();
        var unanswered = 0;
        DateTimeOffset? answered = null;
        for (var round = 1; !live.IsCancellationRequested; round = Math.Min(round + 1, FirstPulls + 1))
        {
            var started = clock.GetTimestamp();
            var first = round <= FirstPulls && !IsSettled();
            await QuietlyAsync(subscription.RenewWhenDueAsync(live), "The subscription was not renewed").ConfigureAwait(false);
            var reply = await subscription.PullAsync(
                subscription.Hold(first ? timings.FirstPull : timings.Pull), timings.Request, live).ConfigureAwait(false);
            var found = Apply(reply);
            if (first && (found == 0 || round == FirstPulls))
            {
                Settle();
            }

            if (clock.GetElapsedTime(confirmed) >= timings.Confirm)
            {
                confirmed = clock.GetTimestamp();
                if (NeedsConfirmation(answered) && unanswered < MostUnansweredQuestions)
                {
                    var asked = clock.GetUtcNow();
                    if (await AskForStatesAsync(subscription, live).ConfigureAwait(false))
                    {
                        (unanswered, answered) = (0, asked);
                    }
                    else
                    {
                        unanswered++;
                    }
                }
            }

            _publish.Give();
            var rest = timings.PullSpacing - clock.GetElapsedTime(started);
            if (rest > TimeSpan.Zero)
            {
                await Task.Delay(rest, clock, live).ConfigureAwait(false);
            }
        }

        live.ThrowIfCancellationRequested();
    }

    private bool NeedsConfirmation(DateTimeOffset? answered)
    {
        lock (_gate)
        {
            if (answered is { } asked)
            {
                _board.EndRingsNotRepeatedSince(asked);
            }

            if (_board.ForgetUnconfirmed(clock.GetUtcNow() - timings.LongestUnconfirmed))
            {
                LogUnconfirmed(logger);
            }

            return _board.HasActive;
        }
    }

    private async Task<bool> AskForStatesAsync(EventSubscription subscription, CancellationToken live)
    {
        lock (_gate)
        {
            _answersUntil = clock.GetUtcNow() + timings.Question + timings.Answer;
        }

        return await QuietlyAsync(subscription.SynchronizeAsync(timings.Question, live), "The camera did not repeat the state of its events")
            .ConfigureAwait(false);
    }

    private bool IsSettled()
    {
        lock (_gate)
        {
            return _settled;
        }
    }

    private void Settle()
    {
        lock (_gate)
        {
            _settled = true;
            _board.Heard(clock.GetUtcNow());
        }
    }

    private int Apply(System.Xml.Linq.XElement reply)
    {
        lock (_gate)
        {
            (_eventsProblem, _pulled) = (null, true);
            var found = 0;
            var now = clock.GetUtcNow();
            var phase = !_settled ? ReadingPhase.Settling : now < _answersUntil ? ReadingPhase.Answering : ReadingPhase.Listening;
            foreach (var reading in EventMessages.Read(reply, VideoSources.Of(_camera!.Profiles, _camera.Video)))
            {
                found++;
                var isNew = phase == ReadingPhase.Settling && _board.WasSilentSince(reading, now - timings.RingMemory);
                if (_board.Apply(reading, now, phase, isNew) && OnvifCanonical.Event(reading) is var (type, payload))
                {
                    Enqueue(new DeviceEventOccurredEvent(Guid.Empty, type, payload, now));
                }
            }

            if (_settled)
            {
                _board.Heard(now);
            }

            return found;
        }
    }

    private void Enqueue(DeviceEventOccurredEvent occurred)
    {
        if (_waiting.Count == MostWaitingEvents)
        {
            _waiting.Dequeue();
        }

        _waiting.Enqueue(occurred);
    }

    private async Task<bool> QuietlyAsync(Task work, string failure)
    {
        try
        {
            await work.ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is OnvifException or OperationCanceledException)
        {
            LogEventDetail(logger, failure, ex.Message);
            return false;
        }
    }

    private async Task BeatAsync(CancellationToken live)
    {
        while (!live.IsCancellationRequested)
        {
            await Task.Delay(timings.Beat, clock, live).ConfigureAwait(false);
            _publish.Give();
        }
    }

    private async Task ProbeLeaseAsync(IPluginConnectionLease? lease, CancellationToken live)
    {
        if (lease is null)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, live).ConfigureAwait(false);
            return;
        }

        while (!live.IsCancellationRequested)
        {
            await Task.Delay(timings.LeaseProbe, clock, live).ConfigureAwait(false);
            try
            {
                if (!await lease.IsStillOwnedAsync(live).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch (Exception ex) when (!live.IsCancellationRequested)
            {
                LogProbeFailed(logger, ex.Message);
                return;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The ONVIF camera {Camera} answers; its clock is {Offset} from this one.")]
    private static partial void LogReachable(ILogger logger, string camera, TimeSpan offset);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Problem}")]
    private static partial void LogLost(ILogger logger, string problem);

    [LoggerMessage(Level = LogLevel.Information, Message = "The camera's events ended and what they said is unknown until they are back: {Reason}")]
    private static partial void LogEventsLost(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The camera never said that a motion or detection ended and does not confirm it; it is unknown now.")]
    private static partial void LogUnconfirmed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "An event {Type} from {Occurred} could not be delivered in time and is dropped.")]
    private static partial void LogEventTooOld(ILogger logger, string type, DateTimeOffset occurred);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{What}: {Reason}")]
    private static partial void LogEventDetail(ILogger logger, string what, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The lease probe failed, which counts as a lost lease: {Reason}")]
    private static partial void LogProbeFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Unexpected failure while {Doing}; trying again.")]
    private static partial void LogUnexpected(ILogger logger, Exception exception, string doing);
}
