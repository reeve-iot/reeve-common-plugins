using System.Collections.Concurrent;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;

namespace Reeve.Plugins.DenonAvr;

internal sealed record DenonAvrOptions(
    string Host, bool Zone2, bool Zone3, bool ShowAllSources, bool UseTelnet, TimeSpan PollInterval)
{
    public IEnumerable<int> Zones
    {
        get
        {
            yield return 1;
            if (Zone2) yield return 2;
            if (Zone3) yield return 3;
        }
    }
}

internal sealed partial class DenonAvrReceiver : IAsyncDisposable
{
    private static readonly string[] StateCommands =
    [
        DenonAvrXml.PowerStatus, DenonAvrXml.SourceStatus, DenonAvrXml.VolumeStatus, DenonAvrXml.MuteStatus,
        DenonAvrXml.SoundModeStatus,
    ];

    private static readonly string[] ZoneCommands =
        [DenonAvrXml.PowerStatus, DenonAvrXml.SourceStatus, DenonAvrXml.VolumeStatus, DenonAvrXml.MuteStatus];

    private static readonly string[] SoundModeCommands =
        [DenonAvrXml.SoundModeStatus, DenonAvrXml.PowerStatus, DenonAvrXml.SourceStatus];

    private static readonly string[] SourceCommands = [DenonAvrXml.RenamedSources, DenonAvrXml.DeletedSources];

    private readonly DenonAvrOptions options;
    private readonly DenonAvrClient client;
    private readonly IPluginHostServices host;
    private readonly IPluginConnectionLease? lease;
    private readonly ILogger logger;
    private readonly DenonAvrIdentity identity;
    private readonly TimeProvider clock;
    private readonly Func<Task> onLeaseLost;
    private readonly int telnetPort;
    private readonly IReadOnlyList<int> httpPorts;

    private readonly ConcurrentDictionary<int, DenonAvrZoneState> zones = new();
    private readonly ConcurrentDictionary<int, DenonAvrReadBack> readBacks = new();
    private readonly Dictionary<int, string> published = [];
    private readonly HashSet<int> missingZones = [];
    private readonly HashSet<int> onlineZones = [];
    private readonly SemaphoreSlim pollGate = new(1, 1);
    private readonly CancellationTokenSource stop = new();
    private readonly CancellationToken stopping;

    private TaskCompletionSource refreshRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DenonAvrTelnetListener? telnet;
    private DenonAvrProfile? profile;
    private bool identified;
    private long confirmedAt;
    private Task? pollLoop;
    private Task? telnetLoop;
    private Task? fenceLoop;
    private volatile bool online;
    private volatile bool paused;
    private volatile string? lastError;
    private int disposed;

    public DenonAvrReceiver(
        DenonAvrOptions options, HttpClient http, IPluginHostServices host, IPluginConnectionLease? lease,
        DenonAvrEndpoints endpoints, DenonAvrIdentity identity, TimeProvider clock, Func<Task> onLeaseLost)
    {
        this.options = options;
        this.host = host;
        this.lease = lease;
        this.identity = identity;
        this.clock = clock;
        this.onLeaseLost = onLeaseLost;
        logger = host.Logger;
        stopping = stop.Token;
        client = new DenonAvrClient(http, options.Host);
        httpPorts = endpoints.HttpPorts;
        telnetPort = endpoints.TelnetPort;
    }

    public TimeSpan FenceInterval { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan TelnetReconnectInterval { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan TelnetIdleInterval { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan ReadingGap { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan ConfirmationLifetime { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan ReadBackInterval { get; init; }

    public TimeSpan ReadBackWindow { get; init; }

    public TimeSpan PowerOnReadBackWindow { get; init; }

    public TimeSpan SoundModeSettleTime { get; init; }

    public bool Online => online;

    public string? LastError => lastError;

    public DenonAvrProfile? Profile => profile;

    public bool TelnetConnected => telnet?.Connected ?? false;

    public IReadOnlyCollection<int> GetMissingZones()
    {
        lock (missingZones) return missingZones.ToArray();
    }

    public IReadOnlyDictionary<int, DenonAvrZoneState> Zones => zones;

    public void Start()
    {
        var token = stopping;
        pollLoop = Task.Run(() => PollLoopAsync(token), CancellationToken.None);
        if (options.UseTelnet)
        {
            telnet = new DenonAvrTelnetListener(options.Host, telnetPort, RequestRefresh, logger, clock)
            {
                ReconnectInterval = TelnetReconnectInterval,
                IdleInterval = TelnetIdleInterval,
            };
            telnetLoop = Task.Run(() => telnet.RunAsync(token), CancellationToken.None);
        }
        if (lease is not null)
            fenceLoop = Task.Run(() => FenceLoopAsync(lease, token), CancellationToken.None);
    }

    public void RequestRefresh() => Volatile.Read(ref refreshRequested).TrySetResult();

    public async Task SendAsync(int zone, DeviceCommand command, CancellationToken ct)
    {
        if (GetMissingZones().Contains(zone))
            throw new InvalidOperationException($"The receiver at {options.Host} reports no zone {zone}, so the command was not sent.");
        if (!online || profile is not { } current || !zones.TryGetValue(zone, out var state))
        {
            RequestRefresh();
            throw new InvalidOperationException(
                $"The receiver at {options.Host} is not online, so the command was not sent. {lastError}".TrimEnd());
        }

        var plan = DenonAvrCommandTranslator.Translate(command, state);
        var readBack = readBacks.GetOrAdd(zone, z => new DenonAvrReadBack(
            token => ReadZoneAsync(profile ?? current, z, token), ReadBackInterval, clock, stopping));
        var sending = new DenonAvrSending();
        if (plan.Power is true) readBack.Sent.Note(sending, plan.Expected.Where(e => e.Name == DenonAvrExpectation.PowerName));
        try
        {
            if (!RecentlyConfirmed()) await ConfirmForCommandAsync(current, ct);
            var switchingOn = plan.Power ?? await IsSwitchingOnAsync(current, state, readBack, sending, ct);
            var window = switchingOn ? PowerOnReadBackWindow : ReadBackWindow;
            await SendStepsAsync(current, plan, state, readBack, sending, window, ct);
            if (plan.Playback != DenonAvrPlaybackEffect.None)
                paused = plan.Playback == DenonAvrPlaybackEffect.Paused;
            var confirmed = await Task.WhenAll(
                ConfirmValuesAsync(readBack, sending, state.Reading, window, ct),
                ConfirmSoundModeAsync(
                    current, sending.SoundMode, () => !readBack.IsLatest(DenonAvrExpectation.SoundModeName, sending.SoundModeClaim), ct));
            Report(confirmed.SelectMany(u => u).ToList(), command.Values.Count);
        }
        catch (Exception ex)
        {
            if (!sending.Begun || (!sending.Arrived && ex is InvalidOperationException)) readBack.Sent.TakeBack(sending);
            ForgetConfirmation();
            throw;
        }
        finally
        {
            RequestRefresh();
        }
    }

    private async Task<bool> IsSwitchingOnAsync(
        DenonAvrProfile current, DenonAvrZoneState state, DenonAvrReadBack readBack, DenonAvrSending sending, CancellationToken ct)
    {
        if (PowerOnTheWay(readBack, sending) is true) return true;
        if (state.Reading.On is false) await EnsureSwitchedOnAsync(current, state.Zone, ct);
        return false;
    }

    private bool? PowerOnTheWay(DenonAvrReadBack readBack, DenonAvrSending sending) =>
        readBack.Sent.Latest(DenonAvrExpectation.PowerName, PowerOnReadBackWindow, sending) is { } power
            ? power.Wanted == DenonAvrExpectation.PowerText(true)
            : null;

    private async Task SendStepsAsync(
        DenonAvrProfile current, DenonAvrCommandPlan plan, DenonAvrZoneState state, DenonAvrReadBack readBack, DenonAvrSending sending,
        TimeSpan window, CancellationToken ct)
    {
        var total = plan.Requests.Count;
        var readsFirst = plan is { SoundMode: not null, SetsPowerOrSource: true };
        var before = readsFirst ? await ReadSoundModeBeforeAsync(current, 0, total, ct) : null;
        var check = readsFirst ? CheckFor(plan, state, readBack, sending, before?.Zone) : null;
        sending.Values = plan.Expected.Select(e => readBack.ProofOf(
            e, state.Reading, e.Name == DenonAvrExpectation.PowerName ? PowerOnReadBackWindow : window, ReadBackWindow, sending)).ToList();
        if (plan.SoundMode is not null) sending.SoundModeClaim = readBack.Claim(DenonAvrExpectation.SoundModeName);
        readBack.Sent.Note(sending, plan.Expected);

        for (var sent = 0; sent < total; sent++)
        {
            if (plan.SoundMode?.RequestIndex == sent)
            {
                if (!readsFirst || before is not null) before = await ReadSoundModeBeforeAsync(current, sent, total, ct);
                check ??= CheckFor(plan, state, readBack, sending, before?.Zone ?? state.Reading);
            }

            sending.Begun = true;
            await SendRequestAsync(current.Port, plan.Requests, sent, ct);
            sending.Arrived = true;
        }

        if (check is not null) sending.SoundMode = new DenonAvrSoundModeProof(check, before, state.Sources, SoundModeSettleTime, clock);
    }

    private DenonAvrSoundModeCheck? CheckFor(
        DenonAvrCommandPlan plan, DenonAvrZoneState state, DenonAvrReadBack readBack, DenonAvrSending sending, DenonAvrZoneReading? zone)
    {
        if (plan.SoundMode is not { } step) return null;
        var power = PowerOnTheWay(readBack, sending);
        var window = power is true ? PowerOnReadBackWindow : ReadBackWindow;
        var source = readBack.Sent.Latest(DenonAvrExpectation.SourceName, window, sending)?.Wanted;
        return DenonAvrSoundModeCheck.For(plan, step, zone, power, source, state.Sources);
    }

    private bool RecentlyConfirmed() =>
        Volatile.Read(ref confirmedAt) is var at and not 0 && clock.GetElapsedTime(at) < ConfirmationLifetime;

    private void ForgetConfirmation() => Volatile.Write(ref confirmedAt, 0);

    private async Task ConfirmForCommandAsync(DenonAvrProfile current, CancellationToken ct)
    {
        try
        {
            await ConfirmAsync(current, ct);
        }
        catch (Exception ex) when (IsReadFailure(ex, ct))
        {
            throw new InvalidOperationException($"{Describe(ex)} The command was not sent.", ex);
        }
    }

    private async Task SendRequestAsync(int port, IReadOnlyList<DenonAvrRequest> requests, int sent, CancellationToken ct)
    {
        var progress = sent == 0 ? "Nothing was executed." : $"{sent} of its {requests.Count} steps were sent before that.";
        if (stopping.IsCancellationRequested) throw GivenUp(progress);
        try
        {
            await client.SendAsync(port, requests[sent], ct);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The receiver at {options.Host} did not confirm the command in time. It may have been executed.", ex);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is { } status)
        {
            throw new InvalidOperationException(
                $"The receiver at {options.Host} refused the command with HTTP status {(int)status}. {progress}", ex);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidOperationException(
                $"The receiver at {options.Host} refused the command: {ex.Message}. {progress}", ex);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
        {
            throw new InvalidOperationException($"The receiver at {options.Host} could not be reached. {progress}", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new TimeoutException(
                $"The connection to the receiver at {options.Host} broke before it confirmed the command. It may have been executed.", ex);
        }
    }

    private InvalidOperationException GivenUp(string progress) =>
        new($"This replica gave up the receiver at {options.Host}, so the command was stopped. {progress}");

    private async Task<DenonAvrSoundModeReport?> ReadSoundModeBeforeAsync(DenonAvrProfile current, int sent, int total, CancellationToken ct)
    {
        var progress = sent == 0 ? "Nothing was executed." : $"{sent} of its {total} steps were sent before that.";
        try
        {
            return await ReadSoundModeAsync(current, ct);
        }
        catch (Exception) when (stopping.IsCancellationRequested)
        {
            throw GivenUp(progress);
        }
        catch (Exception ex) when (IsReadFailure(ex, ct))
        {
            LogSoundModeUnknown(logger, ex, options.Host);
            return null;
        }
    }

    private async Task EnsureSwitchedOnAsync(DenonAvrProfile current, int zone, CancellationToken ct)
    {
        DenonAvrZoneReading reading;
        try
        {
            reading = await ReadZoneAsync(current, zone, ct);
        }
        catch (Exception ex) when (stopping.IsCancellationRequested || IsReadFailure(ex, ct))
        {
            throw new InvalidOperationException($"{CauseOf(ex)} The command was not sent.", ex);
        }

        if (reading.On is false)
            throw new InvalidOperationException(
                $"{NameOf(zone)} of the receiver at {options.Host} is in standby, so the command was not sent. Switch it on and send it again.");
    }

    private static string NameOf(int zone) => zone == 1 ? "The main zone" : $"Zone {zone}";

    private string CauseOf(Exception ex) =>
        stopping.IsCancellationRequested ? $"This replica gave up the receiver at {options.Host}." : Describe(ex);

    private async Task<DenonAvrZoneReading> ReadZoneAsync(DenonAvrProfile current, int zone, CancellationToken ct)
    {
        if (!current.CommandInterface)
        {
            var status = await client.TryGetAsync(current.Port, DenonAvrClient.ZoneStatusPath(zone), ct);
            var mainZone = zone == 1 ? await client.TryGetAsync(current.Port, DenonAvrClient.MainZonePath, ct) : null;
            return DenonAvrXml.ParseStatus(status, mainZone)?.Zone
                ?? throw new InvalidDataException("The receiver did not answer with the status of the zone.");
        }

        var body = await client.TryPostCommandsAsync(current.Port, ZoneCommands, ct)
            ?? throw new InvalidDataException("The receiver refused a command request it accepted before.");
        return DenonAvrXml.ReadZone(DenonAvrXml.ParseCommandResponse(body, ZoneCommands), zone);
    }

    private async Task<IReadOnlyList<DenonAvrUnconfirmed>> ConfirmValuesAsync(
        DenonAvrReadBack readBack, DenonAvrSending sending, DenonAvrZoneReading before, TimeSpan window, CancellationToken ct)
    {
        var open = sending.Values.ToList();
        var started = clock.GetTimestamp();
        while (open.Count > 0)
        {
            var report = await readBack.NextAsync().WaitAsync(ct);
            open.RemoveAll(v => !readBack.IsLatest(v.Value.Name, v.Claim) || (report.Reading is { } reading && v.IsGivenBy(reading)));
            foreach (var value in sending.Values.Where(v => v.Seen)) readBack.Sent.NoteSeen(sending, value.Value.Name);
            if (open.Count == 0) break;
            var settling = report.Failure is null && open.Exists(v => v.Settling);
            var over = clock.GetElapsedTime(started, report.StartedAt) >= window && !settling;
            if (over || stopping.IsCancellationRequested || report.Failure is OperationCanceledException)
                return Unconfirmed(open, report, before, window);
        }

        return [];
    }

    private IReadOnlyList<DenonAvrUnconfirmed> Unconfirmed(
        List<DenonAvrValueProof> open, DenonAvrZoneReport report, DenonAvrZoneReading before, TimeSpan window)
    {
        if (report.Reading is { } reading) return open.Select(v => Unconfirmed(v.Value, before, reading, window)).ToList();

        var failure = report.Failure!;
        if (!stopping.IsCancellationRequested && HasLeftTheNetwork(failure))
            open.RemoveAll(v => v.Value.IsPowerOff && !v.MayBeOld);
        return open.Count == 0
            ? []
            : [new DenonAvrUnconfirmed(
                $"{CauseOf(failure)} The command ({string.Join(", ", open.Select(v => v.Value.Name))}) was sent but not confirmed.",
                false, failure, open.Count)];
    }

    private static bool HasLeftTheNetwork(Exception failure) =>
        failure is OperationCanceledException or IOException or HttpRequestException { StatusCode: null };

    private DenonAvrUnconfirmed Unconfirmed(
        DenonAvrExpectation expectation, DenonAvrZoneReading before, DenonAvrZoneReading after, TimeSpan window)
    {
        var reported = expectation.Reported(after);
        return reported == expectation.Reported(before)
            ? new DenonAvrUnconfirmed(
                $"The {expectation.Name} '{expectation.Wanted}' was sent but not confirmed: after {window.TotalSeconds:0} seconds the receiver at "
                + $"{options.Host} still reports the {expectation.Name} '{reported}'.", false)
            : new DenonAvrUnconfirmed(
                $"The receiver at {options.Host} reports the {expectation.Name} '{reported}' instead of '{expectation.Wanted}'.", true);
    }

    private static void Report(List<DenonAvrUnconfirmed> unconfirmed, int values)
    {
        if (unconfirmed.Count == 0) return;
        var others = values > unconfirmed.Sum(u => u.Values);
        var text = string.Join(" ", unconfirmed.Select(u => u.Text)) + (others ? " The other values of the command were sent." : "");
        var cause = unconfirmed.Select(u => u.Cause).FirstOrDefault(c => c is not null);
        throw unconfirmed.All(u => u.Refused) ? new InvalidOperationException(text, cause) : new TimeoutException(text, cause);
    }

    private async Task<IReadOnlyList<DenonAvrUnconfirmed>> ConfirmSoundModeAsync(
        DenonAvrProfile current, DenonAvrSoundModeProof? proof, Func<bool> replaced, CancellationToken ct)
    {
        if (proof is null) return [];
        var window = proof.Check.PowersOn ? PowerOnReadBackWindow : ReadBackWindow;
        var started = clock.GetTimestamp();
        while (true)
        {
            var began = clock.GetTimestamp();
            var (after, failure) = await TryReadSoundModeAsync(current, ct);
            if (replaced() || (after is not null && proof.IsGivenBy(after))) return [];
            var over = clock.GetElapsedTime(started, began) >= window && (after is null || !proof.Settling);
            if (over || stopping.IsCancellationRequested || failure is OperationCanceledException)
                return [after is not null
                    ? NotSwitched(proof, after, window)
                    : new DenonAvrUnconfirmed($"{CauseOf(failure!)} {SentOnly(proof.Check.Mode)}", false, failure)];
            await Task.Delay(ReadBackInterval, clock, ct);
        }
    }

    private async Task<(DenonAvrSoundModeReport? Report, Exception? Failure)> TryReadSoundModeAsync(DenonAvrProfile current, CancellationToken ct)
    {
        try
        {
            return (await ReadSoundModeAsync(current, ct), null);
        }
        catch (Exception ex) when (stopping.IsCancellationRequested || IsReadFailure(ex, ct))
        {
            return (null, ex);
        }
    }

    private static string SentOnly(string mode) =>
        $"The sound mode '{mode}' was sent but not confirmed, so it may have been set.";

    private DenonAvrUnconfirmed NotSwitched(DenonAvrSoundModeProof proof, DenonAvrSoundModeReport after, TimeSpan window)
    {
        var (check, reported) = (proof.Check, DenonAvrSoundModes.Normalize(after.Mode) ?? "nothing");
        var refused = $"The receiver at {options.Host} did not switch to the sound mode '{check.Mode}' within {window.TotalSeconds:0} seconds:";
        if (after.Zone.On is false)
            return new DenonAvrUnconfirmed($"{refused} its main zone is in standby. Switch it on and send the sound mode again.", true);
        if (proof.MissingSource(after.Zone) is { } source)
            return new DenonAvrUnconfirmed(
                $"The receiver at {options.Host} reports the source '{source}' instead of '{check.NewSource}', which was sent just before. {SentOnly(check.Mode)}", false);

        return proof.Differs
            ? new DenonAvrUnconfirmed($"The receiver at {options.Host} reports '{reported}'. {SentOnly(check.Mode)}", false)
            : new DenonAvrUnconfirmed(
                $"{refused} it still reports '{reported}'. It may still switch, or not support this mode with the current input.", true);
    }

    private async Task<DenonAvrSoundModeReport> ReadSoundModeAsync(DenonAvrProfile current, CancellationToken ct)
    {
        if (!current.CommandInterface)
        {
            var status = await client.TryGetAsync(current.Port, DenonAvrClient.MainZoneStatusPath, ct);
            var mainZone = await client.TryGetAsync(current.Port, DenonAvrClient.MainZonePath, ct);
            var document = DenonAvrXml.ParseStatus(status, mainZone)
                ?? throw new InvalidDataException("The receiver did not answer with its main zone status.");
            return new DenonAvrSoundModeReport(document.SoundMode, document.Zone);
        }

        var body = await client.TryPostCommandsAsync(current.Port, SoundModeCommands, ct)
            ?? throw new InvalidDataException("The receiver refused a command request it accepted before.");
        var answers = DenonAvrXml.ParseCommandResponse(body, SoundModeCommands);
        return new DenonAvrSoundModeReport(DenonAvrXml.ReadSoundMode(answers), DenonAvrXml.ReadZone(answers, 1));
    }

    private async Task<DenonAvrProfile> ConfirmAsync(DenonAvrProfile known, CancellationToken ct)
    {
        var asked = clock.GetTimestamp();
        var confirmed = await ReadIdentityAsync(known, ct);
        Volatile.Write(ref confirmedAt, asked);
        return confirmed;
    }

    private async Task<DenonAvrProfile> ReadIdentityAsync(DenonAvrProfile known, CancellationToken ct)
    {
        if (known.Info is null)
            return DenonAvrXml.ParseStatus(await client.TryGetAsync(known.Port, DenonAvrClient.MainZonePath, ct)) is null
                ? throw new InvalidDataException("The device at the address did not answer with the status of a receiver.")
                : known;

        var body = await client.TryGetAsync(known.Port, DenonAvrClient.DeviceInfoPath, ct);
        if (body is null || DenonAvrXml.ParseDeviceInfo(body) is not { } info)
            throw new InvalidDataException("The device at the address did not answer with the device information of a receiver.");
        identity.Require(options.Host, info, null);
        return known with { Info = info };
    }

    private static bool IsReadFailure(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException or IOException or InvalidDataException
        || (ex is OperationCanceledException && !ct.IsCancellationRequested);

    private string Describe(Exception ex) => ex switch
    {
        DenonAvrOtherReceiverException => ex.Message,
        OperationCanceledException => $"The receiver at {options.Host} did not answer in time.",
        _ => $"The receiver at {options.Host} could not be read: {ex.Message.TrimEnd('.')}.",
    };

    public async Task PollOnceAsync(CancellationToken ct)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
        try
        {
            await ReadAndPublishAsync(either.Token);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested && !ct.IsCancellationRequested)
        {
        }
    }

    private async Task ReadAndPublishAsync(CancellationToken ct)
    {
        await pollGate.WaitAsync(ct);
        try
        {
            var current = await IdentifyAsync(ct);
            var states = await ReadAsync(current, ct);
            profile = current.Info is null ? current : await ConfirmAsync(current, ct);
            identified = true;
            identity.Adopt(profile);
            lastError = null;
            await PublishAsync(profile, states, ct);
        }
        catch (Exception ex) when (IsReadFailure(ex, ct))
        {
            lastError = Describe(ex);
            LogPollFailed(logger, options.Host, ex.Message);
            identified = false;
            ForgetConfirmation();
            if (online) telnet?.Reconnect();
            online = false;
            await MarkOfflineAsync(onlineZones.ToArray(), ct);
        }
        finally
        {
            pollGate.Release();
        }
    }

    private async Task<DenonAvrProfile> IdentifyAsync(CancellationToken ct)
    {
        if (identified && profile is { } known) return known;
        var found = await ProbeAsync(ct);
        identity.Require(options.Host, found.Info, found.FriendlyName);
        return found;
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref refreshRequested, signal);
            var started = clock.GetTimestamp();
            try
            {
                await ReadAndPublishAsync(ct);
                await signal.Task.WaitAsync(options.PollInterval, clock, ct);
                var rest = ReadingGap - clock.GetElapsedTime(started);
                if (rest > TimeSpan.Zero) await Task.Delay(rest, clock, ct);
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogPollLoopFailed(logger, ex, options.Host);
                try { await Task.Delay(options.PollInterval, clock, ct); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task<DenonAvrProfile> ProbeAsync(CancellationToken ct)
    {
        Exception? unreachable = null;
        var unreachablePorts = new List<int>();
        foreach (var port in httpPorts)
        {
            try
            {
                var body = await client.TryGetAsync(port, DenonAvrClient.DeviceInfoPath, ct);
                if (body is not null && DenonAvrXml.ParseDeviceInfo(body) is { HasCommandInterface: true } info)
                    return await DescribeAsync(port, info, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException
                || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                unreachable = ex;
                unreachablePorts.Add(port);
            }
        }

        if (unreachablePorts.Count == httpPorts.Count && unreachable is not null)
            throw new HttpRequestException($"no HTTP port of the receiver answered ({unreachable.Message})", unreachable);
        if (unreachablePorts.Contains(httpPorts[0]))
            throw new InvalidDataException(
                $"port {string.Join(", ", httpPorts.Except(unreachablePorts))} answers, but not as a receiver, " +
                $"and port {httpPorts[0]} does not answer");
        return await DescribeAsync(httpPorts[0], null, ct);
    }

    private async Task<DenonAvrProfile> DescribeAsync(int port, DenonAvrDeviceInfo? info, CancellationToken ct)
    {
        if (info is not null
            && await client.TryPostCommandsAsync(port, [DenonAvrXml.FriendlyName], ct) is { } answer
            && TryParseCommands(answer, [DenonAvrXml.FriendlyName]) is { } answers)
        {
            var named = new DenonAvrProfile(port, info, true, DenonAvrXml.ReadFriendlyName(answers) ?? DefaultName(info));
            LogIdentified(logger, options.Host, port, "the command interface", named.FriendlyName);
            return named;
        }

        var mainZone = await client.TryGetAsync(port, DenonAvrClient.MainZonePath, ct);
        var name = DenonAvrXml.ParseStatus(mainZone)?.FriendlyName ?? DefaultName(info);
        LogIdentified(logger, options.Host, port, "the status documents", name);
        return new DenonAvrProfile(port, info, false, name);
    }

    private static string DefaultName(DenonAvrDeviceInfo? info) => info?.ModelName?.TrimStart('*') ?? "Denon AVR";

    private static IReadOnlyDictionary<string, XElement>? TryParseCommands(string xml, IReadOnlyList<string> commands)
    {
        try
        {
            return DenonAvrXml.ParseCommandResponse(xml, commands);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private Task<IReadOnlyList<DenonAvrZoneState>> ReadAsync(DenonAvrProfile current, CancellationToken ct) =>
        current.CommandInterface ? ReadCommandsAsync(current, ct) : ReadStatusAsync(current, ct);

    private async Task<IReadOnlyList<DenonAvrZoneState>> ReadCommandsAsync(DenonAvrProfile current, CancellationToken ct)
    {
        var answers = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var commands in new[] { StateCommands, SourceCommands })
        {
            var body = await client.TryPostCommandsAsync(current.Port, commands, ct)
                ?? throw new InvalidDataException("The receiver refused a command request it accepted before.");
            foreach (var (command, answer) in DenonAvrXml.ParseCommandResponse(body, commands))
                answers[command] = answer;
        }

        var changes = DenonAvrXml.ReadSourceChanges(answers);
        var soundMode = DenonAvrXml.ReadSoundMode(answers);
        var states = new List<DenonAvrZoneState>();
        foreach (var zone in options.Zones)
        {
            var reading = DenonAvrXml.ReadZone(answers, zone);
            if (zone == 1 && !DenonAvrXml.HasZone(answers, zone))
                throw new InvalidDataException("The receiver did not answer with the power of its main zone.");
            if (zone != 1 && reading.On is null)
            {
                NoteMissingZone(zone);
                continue;
            }

            var functions = current.Info?.SourcesByZone.GetValueOrDefault(zone) ?? [];
            var sources = DenonAvrSourceList.Build(functions, changes, mapFunctionNames: true, options.ShowAllSources);
            states.Add(await CompleteAsync(current, zone, reading, sources, soundMode, ct));
        }

        return states;
    }

    private async Task<IReadOnlyList<DenonAvrZoneState>> ReadStatusAsync(DenonAvrProfile current, CancellationToken ct)
    {
        var states = new List<DenonAvrZoneState>();
        IReadOnlySet<string> hidden = new HashSet<string>();
        foreach (var zone in options.Zones)
        {
            var status = await client.TryGetAsync(current.Port, DenonAvrClient.ZoneStatusPath(zone), ct);
            var mainZone = zone == 1 ? await client.TryGetAsync(current.Port, DenonAvrClient.MainZonePath, ct) : null;
            var document = DenonAvrXml.ParseStatus(status, mainZone);
            if (zone == 1)
                hidden = document?.Changes.Deleted
                    ?? throw new InvalidDataException("The receiver did not answer with its main zone status.");
            if (document is null || (zone != 1 && document.Zone.On is null))
            {
                NoteMissingZone(zone);
                continue;
            }

            var changes = document.Changes with { Deleted = document.Changes.Deleted.Union(hidden).ToHashSet(StringComparer.Ordinal) };
            var described = current.Info?.SourcesByZone.GetValueOrDefault(zone);
            var sources = described is { Count: > 0 }
                ? DenonAvrSourceList.Build(described, changes, mapFunctionNames: true, options.ShowAllSources)
                : DenonAvrSourceList.Build(document.Functions, changes, mapFunctionNames: false, options.ShowAllSources);
            states.Add(await CompleteAsync(current, zone, document.Zone, sources, document.SoundMode, ct));
        }

        return states;
    }

    private async Task<DenonAvrZoneState> CompleteAsync(
        DenonAvrProfile current, int zone, DenonAvrZoneReading reading, DenonAvrSourceList sources, string? soundMode,
        CancellationToken ct)
    {
        var state = new DenonAvrZoneState(zone, reading, sources, zone == 1 ? soundMode : null, null, paused,
            current.ReportsNowPlaying);
        if (!state.HasNowPlaying || reading.On != true || !state.NetworkAudioSelected)
        {
            if (zone == 1) paused = false;
            return state with { Paused = false };
        }

        var body = await client.TryGetAsync(current.Port, DenonAvrClient.NowPlayingPath, ct);
        var nowPlaying = body is null ? null : DenonAvrXml.ParseNowPlaying(body);
        if (nowPlaying is not { Playing: true }) paused = false;
        return state with { NowPlaying = nowPlaying, Paused = paused };
    }

    private void NoteMissingZone(int zone)
    {
        bool first;
        lock (missingZones) first = missingZones.Add(zone);
        if (first) LogMissingZone(logger, options.Host, zone);
    }

    private async Task PublishAsync(DenonAvrProfile current, IReadOnlyList<DenonAvrZoneState> states, CancellationToken ct)
    {
        var present = states.Select(state => state.Zone).ToHashSet();
        lock (missingZones) missingZones.ExceptWith(present);
        await MarkOfflineAsync(onlineZones.Except(present).ToArray(), ct);

        foreach (var state in states)
        {
            var sourceId = DenonAvrStateMapper.SourceId(state.Zone);
            var signature = DenonAvrStateMapper.Signature(current.FriendlyName, state);
            if (!published.TryGetValue(state.Zone, out var known) || known != signature)
            {
                await host.DeviceEvents.DeviceDiscoveredAsync(DenonAvrStateMapper.Discover(current.FriendlyName, state), ct);
                await host.DeviceEvents.DeviceCapabilitiesChangedAsync(sourceId, DenonAvrStateMapper.Describe(state), ct);
                published[state.Zone] = signature;
            }

            zones[state.Zone] = state;
            if (!onlineZones.Contains(state.Zone))
            {
                await host.DeviceEvents.DeviceAvailabilityChangedAsync(sourceId, true, ct);
                onlineZones.Add(state.Zone);
            }

            await host.DeviceEvents.DeviceStateChangedAsync(
                sourceId, DenonAvrStateMapper.Map(current.FriendlyName, state), null, ct);
        }

        online = true;
    }

    private async Task MarkOfflineAsync(IReadOnlyList<int> reported, CancellationToken ct)
    {
        foreach (var zone in reported)
        {
            try
            {
                await host.DeviceEvents.DeviceAvailabilityChangedAsync(DenonAvrStateMapper.SourceId(zone), false, ct);
                onlineZones.Remove(zone);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                LogAvailabilityFailed(logger, ex, options.Host);
            }
        }
    }

    private async Task FenceLoopAsync(IPluginConnectionLease held, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(FenceInterval, clock, ct);

                bool owned;
                try
                {
                    owned = await held.IsStillOwnedAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    LogOwnershipProbeFailed(logger, ex, options.Host);
                    owned = false;
                }

                if (owned) continue;
                LogLeaseLost(logger, options.Host);
                _ = Task.Run(async () =>
                {
                    try { await onLeaseLost(); }
                    catch (Exception ex) { LogEvictionFailed(logger, ex, options.Host); }
                }, CancellationToken.None);
                return;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;

        await stop.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        foreach (var loop in new[] { pollLoop, telnetLoop, fenceLoop })
            if (loop is not null) await loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await pollGate.WaitAsync(CancellationToken.None);
        pollGate.Release();

        if (lease is not null)
        {
            try { await lease.DisposeAsync(); }
            catch (Exception ex) { LogEvictionFailed(logger, ex, options.Host); }
        }

        stop.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[denonavr] {Host} answers on port {Port} through {Interface} as '{Name}'.")]
    private static partial void LogIdentified(ILogger logger, string host, int port, string @interface, string name);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[denonavr] reading {Host} failed ({Reason}); its zones are marked offline until it answers.")]
    private static partial void LogPollFailed(ILogger logger, string host, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[denonavr] the sound mode of {Host} could not be read before a new one is sent.")]
    private static partial void LogSoundModeUnknown(ILogger logger, Exception exception, string host);

    [LoggerMessage(Level = LogLevel.Error, Message = "[denonavr] the poll of {Host} failed unexpectedly; it is repeated.")]
    private static partial void LogPollLoopFailed(ILogger logger, Exception exception, string host);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[denonavr] {Host} reports no zone {Zone}; turn the zone off in the configuration or check the receiver.")]
    private static partial void LogMissingZone(ILogger logger, string host, int zone);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[denonavr] reporting {Host} as offline failed.")]
    private static partial void LogAvailabilityFailed(ILogger logger, Exception exception, string host);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[denonavr] the ownership probe for {Host} failed; the lease counts as lost.")]
    private static partial void LogOwnershipProbeFailed(ILogger logger, Exception exception, string host);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[denonavr] the lease for {Host} is lost; the connection is dropped so another replica can take it.")]
    private static partial void LogLeaseLost(ILogger logger, string host);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[denonavr] releasing {Host} failed.")]
    private static partial void LogEvictionFailed(ILogger logger, Exception exception, string host);
}

internal sealed record DenonAvrEndpoints(IReadOnlyList<int> HttpPorts, int TelnetPort)
{
    public static readonly DenonAvrEndpoints Default =
        new([DenonAvrProfile.LegacyPort, DenonAvrProfile.HeosPort], 23);
}
