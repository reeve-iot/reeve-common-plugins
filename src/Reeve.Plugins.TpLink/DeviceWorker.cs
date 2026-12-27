using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Shared;
using Reeve.Plugins.TpLink.Devices;
using Reeve.Plugins.TpLink.Discovery;
using Reeve.Plugins.TpLink.Protocol;

namespace Reeve.Plugins.TpLink;

internal sealed partial class DeviceWorker(
    FoundDevice found, bool remembered, Func<FoundDevice, IDeviceDialect> connect, IDeviceEventSink events, IPluginConnectionOwnership? ownership,
    DeviceMemory memory, Action requestScan, Timings timings, TimeSpan pollInterval, TimeProvider clock, ILogger logger) : IAsyncDisposable
{
    private const int MissesBeforeOffline = 2;
    private const int MaxBackoffDoublings = 10;
    private const int ConfirmReads = 6;
    private const int CommandAttempts = 2;

    private readonly string sourceId = found.SourceId;
    private readonly TpLinkMapper mapper = new(found.SourceId);
    private readonly SemaphoreSlim deviceGate = new(1, 1);
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly SemaphoreSlim moved = new(0, 1);
    private readonly CancellationTokenSource lifetime = new();

    private volatile FoundDevice current = found;
    private FoundDevice? connectedTo;
    private IDeviceDialect? dialect;
    private IPluginConnectionLease? lease;
    private Task? loop;
    private volatile bool leads;
    private volatile string? problem;
    private volatile bool online;
    private volatile bool announceAgain;
    private volatile bool ignoredImpostor;
    private volatile FoundDevice? offer;
    private volatile RefusedOffer? refusedOffer;
    private volatile bool proven = remembered;
    private volatile bool failed;
    private volatile string name = found.Model;
    private string? announcedSignature;
    private bool announced = remembered;
    private bool reportedOffline;
    private FoundDevice? savedFor;
    private DateTimeOffset? savedAt;
    private int misses;

    public string SourceId => sourceId;

    public string Name => name;

    public bool Leads => leads;

    public bool Online => online;

    public string? Problem
    {
        get
        {
            var reason = online ? null : problem;
            var remark = ignoredImpostor && reason is not null
                ? "An answer without the KLAP login, which this device has used before, was ignored."
                : leads ? refusedOffer?.Remark : null;
            return reason is null || remark is null ? reason ?? remark : $"{reason} {remark}";
        }
    }

    public bool MayBeReplaced => failed && !proven;

    public string Model => current.Model;

    public IPAddress Address => current.EndPoint.Address;

    public DeviceSpeech Speech => current.Speech;

    public void Start() => loop = Task.Run(() => RunAsync(lifetime.Token), CancellationToken.None);

    public void Update(FoundAnswers answers)
    {
        if (memory.KnownOverKlap(answers.Any.Mac) is not null)
        {
            if (online)
            {
                return;
            }

            if (answers.Klap is null && answers.Any.ProvesNothing)
            {
                ignoredImpostor = true;
                return;
            }

            MoveTo(answers.Any);
            return;
        }

        var isServed = online;
        Consider(isServed ? answers.Klap : answers.Offer);
        if (!isServed)
        {
            MoveTo(answers.Served);
        }
    }

    private void MoveTo(FoundDevice device)
    {
        if (device == current)
        {
            return;
        }

        LogMoved(logger, name, device.EndPoint);
        current = device;
        Signal(moved);
        Signal(wake);
    }

    private void Consider(FoundDevice? device)
    {
        if (device is null)
        {
            refusedOffer = refusedOffer is { } last && clock.GetUtcNow() < last.Until ? last with { Remark = null } : null;
            return;
        }

        if (refusedOffer is { } refused && refused.Device == device && clock.GetUtcNow() < refused.Until)
        {
            refusedOffer = refused with { Remark = refused.Reason };
            return;
        }

        offer = device;
        Signal(wake);
    }

    public void Resync()
    {
        announceAgain = true;
        Signal(wake);
    }

    public async Task SendAsync(DeviceCommand command, CancellationToken cancellationToken)
    {
        if (!leads && ownership is not null)
        {
            await ForwardAsync(ownership, command, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        try
        {
            await deviceGate.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("The plugin stopped before the command, so it was not sent.", ex);
        }

        try
        {
            await CarryOutAsync(command, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("The plugin stopped before the command, so it was not sent.", ex);
        }
        finally
        {
            deviceGate.Release();
        }
    }

    private async Task ForwardAsync(IPluginConnectionOwnership peers, DeviceCommand command, CancellationToken cancellationToken)
    {
        try
        {
            await HolderCommand.SendAsync(
                ct => peers.SendDeviceCommandToHolderAsync(SourceId, SourceId, command, ct),
                $"the connection to {name}", "the command", cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex.InnerException is PluginHolderUnavailableException && Problem is { } reason)
        {
            throw new InvalidOperationException($"{name} is not connected: {reason} The command was not sent.", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync().ConfigureAwait(false);
        if (loop is not null)
        {
            try
            {
                await loop.WaitAsync(timings.Stop, clock).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                logger.LogWarning("[tplink] the worker of {Name} did not finish in time.", name);
            }
        }

        await ReleaseLeaseAsync().ConfigureAwait(false);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (await TryLeadAsync(cancellationToken).ConfigureAwait(false))
                {
                    await PollWhileLeadingAsync(cancellationToken).ConfigureAwait(false);
                    await StepDownAsync().ConfigureAwait(false);
                }

                problem = null;
                failed = false;
                await Task.Delay(WithJitter(timings.FollowerRetry), clock, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                await RecoverAsync(ex, cancellationToken).ConfigureAwait(false);
            }
        }

        await StepDownAsync().ConfigureAwait(false);
    }

    private async Task<bool> TryLeadAsync(CancellationToken cancellationToken)
    {
        if (leads)
        {
            return true;
        }

        if (ownership is not null)
        {
            lease = await ownership.TryAcquireAsync(SourceId, cancellationToken).ConfigureAwait(false);
            if (lease is null)
            {
                return false;
            }
        }

        if (!announced && await memory.WasServedAsync(current.Mac, cancellationToken).ConfigureAwait(false))
        {
            announced = true;
            proven = true;
        }

        announcedSignature = null;
        leads = true;
        return true;
    }

    private async Task PollWhileLeadingAsync(CancellationToken cancellationToken)
    {
        while (await StillLeadsAsync(cancellationToken).ConfigureAwait(false))
        {
            await deviceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await PublishAsync(await ReadAsync(withMeters: true, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                deviceGate.Release();
            }

            await WaitForNextPollAsync(cancellationToken).ConfigureAwait(false);
        }

        LogHandedOver(logger, name);
    }

    private async Task WaitForNextPollAsync(CancellationToken cancellationToken)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease?.Lost ?? CancellationToken.None);
        await WaitAsync(wake, timings.Poll ?? pollInterval, waiting.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task WaitAsync(SemaphoreSlim signal, TimeSpan time, CancellationToken cancellationToken)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await Task.WhenAny(signal.WaitAsync(either.Token), Task.Delay(time, clock, either.Token)).ConfigureAwait(false);
        await either.CancelAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task<bool> StillLeadsAsync(CancellationToken cancellationToken)
    {
        if (ownership is null)
        {
            return true;
        }

        if (lease is not { } held || held.Lost.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            return await held.IsStillOwnedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[tplink] the lease probe for {Name} failed; treating the lease as lost.", name);
            return false;
        }
    }

    private async Task<DeviceReading> ReadAsync(bool withMeters, CancellationToken cancellationToken)
    {
        if (current.ProvesNothing && memory.KnownOverKlap(current.Mac) is { } known)
        {
            ignoredImpostor = true;
            current = known;
        }

        if (Interlocked.Exchange(ref offer, null) is { } offered && current.ProvesNothing
            && await TryOfferAsync(offered, withMeters, cancellationToken).ConfigureAwait(false) is { } confirmed)
        {
            return confirmed;
        }

        var target = current;
        if (dialect is null || connectedTo != target)
        {
            dialect = connect(target);
            connectedTo = target;
            moved.Wait(0, CancellationToken.None);
        }

        var reading = await dialect.ReadAsync(withMeters, cancellationToken).ConfigureAwait(false);
        return reading.Mac == target.Mac ? reading : throw new TpLinkOtherDeviceException();
    }

    private async Task<DeviceReading?> TryOfferAsync(FoundDevice offered, bool withMeters, CancellationToken cancellationToken)
    {
        try
        {
            var candidate = connect(offered);
            var reading = await candidate.ReadAsync(withMeters, cancellationToken).ConfigureAwait(false);
            if (reading.Mac != offered.Mac)
            {
                throw new TpLinkOtherDeviceException();
            }

            LogMoved(logger, name, offered.EndPoint);
            current = offered;
            connectedTo = offered;
            dialect = candidate;
            refusedOffer = null;
            return reading;
        }
        catch (TpLinkException ex)
        {
            var remark = $"It is served without a login, because the KLAP login that is also offered under its MAC address at {offered.EndPoint.Address} failed: {Sentence(ex)}";
            var pause = ex is TpLinkUnusableException ? timings.UnusableRetry : timings.LongestRetry;
            refusedOffer = new RefusedOffer(offered, clock.GetUtcNow() + pause, remark, remark);
            LogOfferRefused(logger, name, offered.EndPoint, Sentence(ex));
            return null;
        }
    }

    private async Task PublishAsync(DeviceReading reading, CancellationToken cancellationToken)
    {
        if (!await StillLeadsAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        name = reading.Name;
        var (described, signature) = mapper.Describe(reading);
        if (signature != announcedSignature || announceAgain)
        {
            announceAgain = false;
            await events.DeviceDiscoveredAsync(described, cancellationToken).ConfigureAwait(false);
            announcedSignature = signature;
            announced = true;
        }

        await events.DeviceStateChangedAsync(SourceId, mapper.State(reading, clock.GetUtcNow()), rawVendorPayload: null, cancellationToken).ConfigureAwait(false);
        savedAt = await memory.SaveAsync(connectedTo!, savedFor == connectedTo ? savedAt : null, cancellationToken).ConfigureAwait(false);
        savedFor = connectedTo;
        misses = 0;
        reportedOffline = false;
        problem = null;
        failed = false;
        proven = true;
        ignoredImpostor = false;
        online = true;
    }

    private async Task RecoverAsync(Exception ex, CancellationToken cancellationToken)
    {
        misses++;
        problem = Sentence(ex);
        failed = true;
        var isUnusable = ex is TpLinkUnusableException;
        var pause = isUnusable ? timings.UnusableRetry : Backoff();
        LogMissed(logger, ex is TpLinkException ? null : ex, name, current.EndPoint, problem, pause);
        try
        {
            if (isUnusable || misses >= MissesBeforeOffline)
            {
                await ReportOfflineAsync(cancellationToken).ConfigureAwait(false);
                await StepDownAsync().ConfigureAwait(false);
                requestScan();
            }

            await WaitAsync(moved, pause, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private TimeSpan Backoff()
    {
        var pause = timings.FirstRetry * Math.Pow(2, Math.Min(misses - 1, MaxBackoffDoublings));
        return pause < timings.LongestRetry ? pause : timings.LongestRetry;
    }

    private async Task ReportOfflineAsync(CancellationToken cancellationToken)
    {
        online = false;
        if (!announced || reportedOffline || !leads || !await StillLeadsAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await events.DeviceAvailabilityChangedAsync(SourceId, false, cancellationToken).ConfigureAwait(false);
            reportedOffline = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "[tplink] {Name} could not be reported offline.", name);
        }
    }

    private async Task StepDownAsync()
    {
        var entered = await deviceGate.WaitAsync(timings.Stop, CancellationToken.None).ConfigureAwait(false);
        try
        {
            dialect = null;
            online = false;
            await ReleaseLeaseAsync().ConfigureAwait(false);
        }
        finally
        {
            if (entered)
            {
                deviceGate.Release();
            }
        }
    }

    private async Task ReleaseLeaseAsync()
    {
        leads = false;
        if (Interlocked.Exchange(ref lease, null) is not { } held)
        {
            return;
        }

        try
        {
            await held.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[tplink] releasing the lease of {Name} failed; it expires on its own.", name);
        }
    }

    private async Task CarryOutAsync(DeviceCommand command, CancellationToken cancellationToken)
    {
        if (!leads)
        {
            throw new InvalidOperationException(Problem is { } reason
                ? $"{name} is not connected: {reason} The command was not sent."
                : $"{name} is not connected here at the moment, so the command was not sent. It is safe to send it again.");
        }

        for (var attempt = 1; ; attempt++)
        {
            var before = await ReadBeforeCommandAsync(cancellationToken).ConfigureAwait(false);
            var change = DeviceChange.From(command, before);
            if (await TrySendAsync(dialect!.Translate(change, before), attempt == CommandAttempts, cancellationToken).ConfigureAwait(false))
            {
                await ConfirmAsync(change, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
    }

    private async Task<DeviceReading> ReadBeforeCommandAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await ReadAsync(withMeters: false, cancellationToken).ConfigureAwait(false);
        }
        catch (TpLinkException ex)
        {
            Signal(wake);
            throw new InvalidOperationException($"{Sentence(ex)} The command was not sent.", ex);
        }
    }

    private async Task<bool> TrySendAsync(IReadOnlyList<JsonObject> messages, bool isLastAttempt, CancellationToken cancellationToken)
    {
        for (var done = 0; done < messages.Count; done++)
        {
            try
            {
                await dialect!.SendAsync(messages[done], cancellationToken).ConfigureAwait(false);
            }
            catch (TpLinkSessionException) when (!isLastAttempt)
            {
                return false;
            }
            catch (Exception ex) when (ex is TpLinkRefusedException or TpLinkSessionException)
            {
                Signal(wake);
                throw done == 0
                    ? new InvalidOperationException($"{Sentence(ex)} The command was not carried out.", ex)
                    : new TimeoutException($"{Sentence(ex)} {done} of {messages.Count} parts of the command were carried out before.", ex);
            }
            catch (Exception ex) when (ex is TpLinkException or OperationCanceledException)
            {
                Signal(wake);
                throw new TimeoutException($"{Sentence(ex)} The command may have been carried out.", ex);
            }
        }

        return true;
    }

    private async Task ConfirmAsync(DeviceChange change, CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try
        {
            for (var read = 1; read <= ConfirmReads; read++)
            {
                try
                {
                    if (change.IsShownBy(await ReadAsync(withMeters: false, cancellationToken).ConfigureAwait(false)))
                    {
                        await PublishConfirmedAsync(cancellationToken).ConfigureAwait(false);
                        return;
                    }
                }
                catch (TpLinkException ex)
                {
                    failure = ex;
                }

                if (read < ConfirmReads)
                {
                    await Task.Delay(timings.ConfirmPause, clock, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException ex)
        {
            failure = ex;
        }

        Signal(wake);
        throw new TimeoutException($"{name} accepted the command but does not show the requested state. The command may have been carried out.", failure);
    }

    private async Task PublishConfirmedAsync(CancellationToken cancellationToken)
    {
        try
        {
            await PublishAsync(await ReadAsync(withMeters: true, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[tplink] {Name} carried out a command, but its new state could not be published yet.", name);
            Signal(wake);
        }
    }

    private static string Sentence(Exception ex)
    {
        var text = ex is OperationCanceledException ? "The command was cut off" : ex.Message.TrimEnd();
        return text.EndsWith('.') ? text : $"{text}.";
    }

    private static TimeSpan WithJitter(TimeSpan time) =>
        time + TimeSpan.FromMilliseconds(RandomNumberGenerator.GetInt32(0, (int)(time.TotalMilliseconds / 2) + 1));

    private static void Signal(SemaphoreSlim signal)
    {
        try
        {
            signal.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[tplink] {Name} now answers at {EndPoint}.")]
    private static partial void LogMoved(ILogger logger, string name, IPEndPoint endPoint);

    [LoggerMessage(Level = LogLevel.Information, Message = "[tplink] another replica takes over {Name}.")]
    private static partial void LogHandedOver(ILogger logger, string name);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[tplink] {Name} at {EndPoint}: {Problem} Next attempt in {Pause}.")]
    private static partial void LogMissed(ILogger logger, Exception? exception, string name, IPEndPoint endPoint, string problem, TimeSpan pause);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[tplink] {Name}: the KLAP login offered at {EndPoint} failed, so the device keeps its present protocol. {Problem}")]
    private static partial void LogOfferRefused(ILogger logger, string name, IPEndPoint endPoint, string problem);

    private sealed record RefusedOffer(FoundDevice Device, DateTimeOffset Until, string Reason, string? Remark);
}
