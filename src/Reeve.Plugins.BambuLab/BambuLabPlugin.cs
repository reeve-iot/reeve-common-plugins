using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.BambuLab.Canonical;
using Reeve.Plugins.BambuLab.Protocol;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.BambuLab;

internal sealed partial class BambuLabPlugin : IInputPlugin, ICameraPlaneIngestSource
{
    internal const string FollowerNote = "follower — another replica holds the printer connection";

    internal const string ReadOnlyNote =
        "Read-only: the printer accepts only signed commands. Turn on LAN Only Mode and Developer Mode on the " +
        "printer's screen to control it from Reeve.";

    private const string CameraUsername = "bblp";
    private const int DefaultCameraPort = 322;
    private const string DefaultCameraPath = "/streaming/live/1";
    private const double BackoffJitter = 0.5;

    private readonly Guid instanceId;
    private readonly IPluginHostServices host;
    private readonly ILogger logger;
    private readonly IPluginConnectionOwnership? ownership;
    private readonly BambuLabConfig? config;
    private readonly string? configError;
    private readonly BambuRequests requests = new();
    private readonly Lock healthGate = new();

    private readonly Dictionary<string, TypedDiscoveredDevice> announced = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CanonicalDevice> published = new(StringComparer.Ordinal);
    private readonly HashSet<string> onlineDevices = new(StringComparer.Ordinal);
    private readonly HashSet<string> unverifiedDevices = new(StringComparer.Ordinal);

    private CancellationTokenSource? lifetimeCts;
    private Task? workerTask;
    private Action<AssemblyLoadContext>? unloadHandler;
    private IPluginConnectionLease? lease;

    private JsonObject print = new();
    private JsonArray? modules;

    private string? notConfiguredReason;
    private string? condition;
    private bool connected;
    private int failedAttempts;

    private volatile bool started;
    private volatile bool isLeader;
    private volatile bool following;
    private int resyncRequested;
    private volatile BambuPrinterLink? link;
    private volatile PrinterSnapshot? current;
    private volatile ChannelWriter<WorkItem>? work;

    public BambuLabPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        this.instanceId = instanceId;
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        logger = host.Logger;
        ownership = host.TryGet<IPluginConnectionOwnership>();

        try
        {
            this.config = BambuLabConfig.Parse(config);
        }
        catch (ArgumentException ex)
        {
            configError = ex.Message;
        }
    }

    private enum WorkKind
    {
        Report,
        Closed,
        Resync,
    }

    public bool SupportsTypedCommands => true;

    internal BambuLabConfig? Config => config;

    internal TimeSpan FollowerRetryInterval { get; set; } = TimeSpan.FromSeconds(15);

    internal TimeSpan LeaseProbeInterval { get; set; } = TimeSpan.FromSeconds(15);

    internal TimeSpan ReconnectBackoffMin { get; set; } = TimeSpan.FromSeconds(2);

    internal TimeSpan ReconnectBackoffMax { get; set; } = TimeSpan.FromSeconds(60);

    internal TimeSpan FingerprintProbeInterval { get; set; } = TimeSpan.FromSeconds(60);

    internal TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(15);

    internal TimeSpan AnswerWait { get; set; } = TimeSpan.FromSeconds(3);

    internal TimeSpan SilenceLimit { get; set; } = TimeSpan.FromMinutes(5);

    internal TimeSpan FullReportLimit { get; set; } = TimeSpan.FromMinutes(1);

    internal TimeSpan MinPublishInterval { get; set; } = TimeSpan.FromSeconds(2);

    internal TimeSpan VersionWait { get; set; } = TimeSpan.FromSeconds(10);

    internal TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (config is null)
        {
            LogNotConfigured(logger, instanceId, configError);
            return Task.CompletedTask;
        }

        if (workerTask is not null)
        {
            return Task.CompletedTask;
        }

        LogStarting(logger, instanceId, config.Serial, config.Endpoint);

        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lifetimeCts = cts;
        started = true;

        var context = AssemblyLoadContext.GetLoadContext(typeof(BambuLabPlugin).Assembly);
        if (context is not null)
        {
            unloadHandler = _ => CancelQuietly(cts);
            context.Unloading += unloadHandler;
        }

        workerTask = Task.Run(() => RunAsync(cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        started = false;

        if (lifetimeCts is not null)
        {
            await lifetimeCts.CancelAsync().ConfigureAwait(false);
        }

        if (workerTask is not null)
        {
            try
            {
                await workerTask.WaitAsync(StopTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                logger.LogWarning("The Bambu Lab plugin worker did not finish within the timeout; releasing resources anyway.");
            }

            workerTask = null;
        }

        await TeardownAsync().ConfigureAwait(false);
        Interlocked.Exchange(ref lifetimeCts, null)?.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None).ConfigureAwait(false);

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (config is null || !started)
        {
            return;
        }

        if (ownership is not null && !isLeader)
        {
            await HolderCommand.SendAsync(
                ct => ownership.TriggerResyncOnHolderAsync(config.LeaseResourceId, ct),
                "the printer connection", "the resync", cancellationToken).ConfigureAwait(false);
            return;
        }

        Volatile.Write(ref resyncRequested, 1);
        work?.TryWrite(new WorkItem(WorkKind.Resync, null, null));
    }

    public Task SendDeviceCommandAsync(
        string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            "The Bambu Lab plugin accepts typed canonical commands only. The vendor properties (bambu.*) are read-only.");

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (config is null)
        {
            throw new InvalidOperationException("The plugin is not configured yet, so the command was not sent.");
        }

        if (ownership is not null && !isLeader)
        {
            await HolderCommand.SendAsync(
                ct => ownership.SendDeviceCommandToHolderAsync(config.LeaseResourceId, deviceSourceId, command, ct),
                "the printer connection", "the command", cancellationToken).ConfigureAwait(false);
            return;
        }

        var openLink = link;
        var snapshot = current;
        if (openLink is null || snapshot is null)
        {
            throw new InvalidOperationException("The printer is not connected, so the command was not sent.");
        }

        var commands = BambuCommandTranslator.Translate(config, snapshot, requests, deviceSourceId, command);
        await openLink.CommandAsync(commands, AnswerWait, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<CameraPlaneIngest?> GetPlaneIngestAsync(string deviceSourceId, CancellationToken cancellationToken = default)
    {
        if (config is null || !string.Equals(deviceSourceId, BambuDevices.Camera(config.Serial), StringComparison.Ordinal))
        {
            return ValueTask.FromResult<CameraPlaneIngest?>(null);
        }

        var snapshot = current;
        if (snapshot is not null && snapshot.CameraUrl is null)
        {
            return ValueTask.FromResult<CameraPlaneIngest?>(null);
        }

        var reported = snapshot?.CameraUrl;
        var address = new UriBuilder(
            reported?.Scheme ?? "rtsps",
            config.Host,
            reported is { Port: > 0 } ? reported.Port : DefaultCameraPort,
            reported?.AbsolutePath ?? DefaultCameraPath).Uri;
        return ValueTask.FromResult<CameraPlaneIngest?>(CameraPlaneIngest.Pull(address, CameraUsername, config.AccessCode));
    }

    public PluginHealthReport GetHealth()
    {
        var now = DateTimeOffset.UtcNow;

        if (config is null)
        {
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, configError, now);
        }

        if (!started)
        {
            return new PluginHealthReport(PluginHealthStatus.Unknown, "Not started.", now);
        }

        if (!isLeader)
        {
            return following
                ? new PluginHealthReport(PluginHealthStatus.Healthy, FollowerNote, now)
                : new PluginHealthReport(PluginHealthStatus.Unknown, "Starting.", now);
        }

        lock (healthGate)
        {
            if (notConfiguredReason is not null)
            {
                return new PluginHealthReport(PluginHealthStatus.NotConfigured, notConfiguredReason, now);
            }

            if (condition is not null)
            {
                return new PluginHealthReport(PluginHealthStatus.Degraded, condition, now);
            }

            if (!connected)
            {
                return new PluginHealthReport(PluginHealthStatus.Unknown, "Connecting to the printer.", now);
            }
        }

        return new PluginHealthReport(
            PluginHealthStatus.Healthy, current is { SignatureRequired: true } ? ReadOnlyNote : null, now);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                delay = await TakeTurnAsync(ct).ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                var misconfigured = await OnConnectionFaultAsync(ex, ct).ConfigureAwait(false);
                delay = misconfigured ? Backoff(ReconnectBackoffMax) : NextBackoff();
            }

            await RestAsync(delay, ct).ConfigureAwait(false);
        }

        await ReleaseLeaseAsync().ConfigureAwait(false);
    }

    private async Task RestAsync(TimeSpan delay, CancellationToken ct)
    {
        while (delay > TimeSpan.Zero && !ct.IsCancellationRequested)
        {
            var slice = isLeader ? Min(delay, LeaseProbeInterval) : delay;
            await Task.Delay(slice, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            delay -= slice;
            if (delay > TimeSpan.Zero && isLeader && !ct.IsCancellationRequested && !await StillOwnsLeaseAsync(ct).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    private async Task<BambuPrinterLink?> ConnectWhileOwnedAsync(Channel<WorkItem> queue, CancellationToken ct)
    {
        using var abandon = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var connecting = BambuPrinterLink.ConnectAsync(
            config!,
            report => queue.Writer.TryWrite(new WorkItem(WorkKind.Report, report, null)),
            reason => queue.Writer.TryWrite(new WorkItem(WorkKind.Closed, null, reason)),
            ConnectTimeout,
            abandon.Token);

        BambuPrinterLink? opened = null;
        try
        {
            while (await Task.WhenAny(connecting, Task.Delay(LeaseProbeInterval, abandon.Token)).ConfigureAwait(false) != connecting)
            {
                if (!await StillOwnsLeaseAsync(ct).ConfigureAwait(false))
                {
                    return null;
                }

                ct.ThrowIfCancellationRequested();
            }

            opened = await connecting.ConfigureAwait(false);
            return opened;
        }
        finally
        {
            await abandon.CancelAsync().ConfigureAwait(false);
            await ((Task)connecting).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (opened is null && connecting.IsCompletedSuccessfully)
            {
                await connecting.Result.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<TimeSpan> TakeTurnAsync(CancellationToken ct)
    {
        if (!await TryPromoteAsync(ct).ConfigureAwait(false))
        {
            return Jitter(FollowerRetryInterval, 0.5);
        }

        if (!await StillOwnsLeaseAsync(ct).ConfigureAwait(false))
        {
            logger.LogWarning("Lost the printer connection lease; a peer takes the printer over.");
            await StepDownAsync().ConfigureAwait(false);
            return TimeSpan.Zero;
        }

        if (config!.CertificateSha256 is null)
        {
            await ReportPresentedFingerprintAsync(ct).ConfigureAwait(false);
            return FingerprintProbeInterval;
        }

        await RunConnectionAsync(ct).ConfigureAwait(false);
        return TimeSpan.Zero;
    }

    private async Task ReportPresentedFingerprintAsync(CancellationToken ct)
    {
        var fingerprint = await BambuCertificateProbe
            .ReadFingerprintAsync(config!.Host, config.Port, ConnectTimeout, ct).ConfigureAwait(false);
        lock (healthGate)
        {
            condition = null;
            notConfiguredReason =
                $"The printer at {config.Endpoint} presents a TLS certificate with the SHA-256 fingerprint " +
                $"{BambuLabConfig.FormatFingerprint(fingerprint)}. Check that this address is your printer, then enter the " +
                "fingerprint as the certificate fingerprint to connect.";
        }

        await MarkOfflineAsync(ct).ConfigureAwait(false);
    }

    private async Task RunConnectionAsync(CancellationToken ct)
    {
        var queue = Channel.CreateUnbounded<WorkItem>(new UnboundedChannelOptions { SingleReader = true });
        BambuPrinterLink? opened = null;
        try
        {
            opened = await ConnectWhileOwnedAsync(queue, ct).ConfigureAwait(false);
            if (opened is null)
            {
                return;
            }

            print = new JsonObject();
            modules = null;
            current = null;
            link = opened;
            work = queue.Writer;

            await opened.SendAsync(requests.GetVersion(), ct).ConfigureAwait(false);
            await opened.SendAsync(requests.PushAll(), ct).ConfigureAwait(false);

            await PumpAsync(queue.Reader, ct).ConfigureAwait(false);
        }
        finally
        {
            work = null;
            link = null;
            if (opened is not null)
            {
                await opened.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task PumpAsync(ChannelReader<WorkItem> reader, CancellationToken ct)
    {
        var pump = new PumpState(DateTimeOffset.UtcNow, LeaseProbeInterval);

        while (true)
        {
            var item = await ReadAsync(reader, NextWait(pump), ct).ConfigureAwait(false);
            while (item is { } next)
            {
                Handle(pump, next);
                item = reader.TryRead(out var more) ? more : null;
            }

            await PublishIfDueAsync(pump, ct).ConfigureAwait(false);

            if (DateTimeOffset.UtcNow >= pump.LeaseCheckAt && !await KeepsConnectionAsync(pump, ct).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    private TimeSpan NextWait(PumpState pump)
    {
        var now = DateTimeOffset.UtcNow;
        var wait = pump.LeaseCheckAt - now;
        if (!pump.Dirty || !pump.HasFullState)
        {
            return wait;
        }

        var versionDeadline = pump.ConnectedAt + VersionWait;
        var publishAt = modules is null && pump.PublishAllowedAt < versionDeadline ? versionDeadline : pump.PublishAllowedAt;
        return Min(wait, publishAt - now);
    }

    private void Handle(PumpState pump, WorkItem item)
    {
        switch (item.Kind)
        {
            case WorkKind.Report:
                pump.LastReportAt = DateTimeOffset.UtcNow;
                pump.Dirty |= Apply(item.Report!);
                pump.HasFullState |= item.Report!["print"] is JsonObject report && BambuReportMerger.IsFullState(report);
                break;
            case WorkKind.Resync:
                pump.Dirty = true;
                break;
            default:
                throw new IOException($"The printer connection closed: {item.Reason}");
        }
    }

    private async Task PublishIfDueAsync(PumpState pump, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var versionKnown = modules is not null || now >= pump.ConnectedAt + VersionWait;
        if (!pump.Dirty || !pump.HasFullState || now < pump.PublishAllowedAt || !versionKnown)
        {
            return;
        }

        try
        {
            var force = Interlocked.Exchange(ref resyncRequested, 0) == 1;
            var taken = false;
            try
            {
                taken = await PublishAsync(force, ct).ConfigureAwait(false);
            }
            finally
            {
                if (force && !taken)
                {
                    Volatile.Write(ref resyncRequested, 1);
                }
            }

            if (taken)
            {
                failedAttempts = 0;
            }

            pump.Dirty = false;
            pump.PublishAllowedAt = now + MinPublishInterval;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not BambuUnsupportedDeviceException)
        {
            LogPublishFailed(logger, ex.Message);
            lock (healthGate)
            {
                condition = $"Reeve did not take the printer's state: {ex.Message}";
            }

            pump.PublishAllowedAt = now + ReconnectBackoffMin;
        }
    }

    private async Task<bool> KeepsConnectionAsync(PumpState pump, CancellationToken ct)
    {
        if (!await StillOwnsLeaseAsync(ct).ConfigureAwait(false))
        {
            logger.LogWarning("Lost the printer connection lease; closing the connection so a peer can take over.");
            await StepDownAsync().ConfigureAwait(false);
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        if (now - pump.LastReportAt > SilenceLimit)
        {
            throw new TimeoutException($"The printer sent no report for {(now - pump.LastReportAt).TotalSeconds:0} s.");
        }

        if (!pump.HasFullState && now - pump.ConnectedAt > FullReportLimit)
        {
            throw new TimeoutException(
                $"The printer accepted the connection but sent no full state for serial number {config!.Serial}. Check the " +
                "serial number.");
        }

        if (BambuModels.Firmware(modules) is null)
        {
            await link!.SendAsync(requests.GetVersion(), ct).ConfigureAwait(false);
        }

        pump.LeaseCheckAt = now + LeaseProbeInterval;
        return true;
    }

    private static async Task<WorkItem?> ReadAsync(ChannelReader<WorkItem> reader, TimeSpan wait, CancellationToken ct)
    {
        if (reader.TryRead(out var ready))
        {
            return ready;
        }

        if (wait <= TimeSpan.Zero)
        {
            return null;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(wait);
        try
        {
            return await reader.ReadAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private bool Apply(JsonObject report)
    {
        if (report["print"] is JsonObject printSection)
        {
            if (BambuJson.Text(printSection["result"]) is { } result
                && result.StartsWith("fail", StringComparison.OrdinalIgnoreCase))
            {
                LogCommandRejected(
                    logger, BambuJson.Text(printSection["command"]) ?? "?", BambuJson.Text(printSection["reason"]) ?? "no reason given");
            }

            return BambuReportMerger.MergeReport(print, printSection);
        }

        if (report["info"] is JsonObject info
            && BambuJson.Text(info["command"]) == "get_version"
            && info["module"] is JsonArray reportedModules
            && !JsonNode.DeepEquals(modules, reportedModules))
        {
            if (BambuModels.Serial(reportedModules) is { } serial
                && !string.Equals(serial, config!.Serial, StringComparison.OrdinalIgnoreCase))
            {
                throw new BambuOtherPrinterException(serial);
            }

            modules = (JsonArray)reportedModules.DeepClone();
            return true;
        }

        return false;
    }

    private async Task<bool> PublishAsync(bool force, CancellationToken ct)
    {
        var snapshot = BambuReportReader.Read(print, modules);
        if (!snapshot.Ready)
        {
            return false;
        }

        if (snapshot.Model == BambuModels.LaserEngraver)
        {
            throw new BambuUnsupportedDeviceException(snapshot.Model);
        }

        current = snapshot;

        foreach (var descriptor in BambuProjection.Describe(config!, snapshot))
        {
            if (force || !announced.TryGetValue(descriptor.SourceId, out var known) || !DeviceEquality.Same(known, descriptor))
            {
                await host.DeviceEvents.DeviceDiscoveredAsync(descriptor, ct).ConfigureAwait(false);
                announced[descriptor.SourceId] = descriptor;
            }
        }

        var states = BambuProjection.Map(config!, snapshot, DateTimeOffset.UtcNow);
        foreach (var state in states)
        {
            var comparable = state with { LastUpdateUtc = null };
            if (force || !published.TryGetValue(state.SourceId, out var known) || !DeviceEquality.Same(known, comparable))
            {
                await host.DeviceEvents.DeviceStateChangedAsync(state.SourceId, state, rawVendorPayload: null, ct)
                    .ConfigureAwait(false);
                published[state.SourceId] = comparable;
            }
        }

        var present = states.Select(s => s.SourceId).ToHashSet(StringComparer.Ordinal);
        foreach (var sourceId in present)
        {
            if (onlineDevices.Add(sourceId))
            {
                await host.DeviceEvents.DeviceAvailabilityChangedAsync(sourceId, true, ct).ConfigureAwait(false);
            }
        }

        unverifiedDevices.ExceptWith(present);
        foreach (var gone in onlineDevices.Where(id => !present.Contains(id)).Concat(unverifiedDevices).ToList())
        {
            await host.DeviceEvents.DeviceAvailabilityChangedAsync(gone, false, ct).ConfigureAwait(false);
            onlineDevices.Remove(gone);
            unverifiedDevices.Remove(gone);
            published.Remove(gone);
        }

        lock (healthGate)
        {
            connected = true;
            condition = null;
            notConfiguredReason = null;
        }

        return true;
    }

    private async Task<bool> OnConnectionFaultAsync(Exception ex, CancellationToken ct)
    {
        var reason = ex is TimeoutException ? ex.Message : ex.GetBaseException().Message;
        string? misconfiguration = ex switch
        {
            BambuCertificateMismatchException mismatch =>
                $"The printer at {config!.Endpoint} presented a certificate with the SHA-256 fingerprint " +
                $"{BambuLabConfig.FormatFingerprint(mismatch.PresentedFingerprint)}, not the configured one, so the plugin " +
                "did not send the access code. If you reset or replaced the printer, enter the new fingerprint; " +
                "otherwise something else answers at this address.",
            BambuAccessDeniedException =>
                $"The printer at {config!.Endpoint} refused the access code. Enter the code its screen shows now; the " +
                "printer makes a new one when LAN access is reset.",
            BambuOtherPrinterException other =>
                $"The printer at {config!.Endpoint} has the serial number {other.Serial}, not the configured {config.Serial}. " +
                "Correct the address or the serial number.",
            BambuUnsupportedDeviceException unsupported =>
                $"The device at {config!.Endpoint} is a Bambu Lab {unsupported.Model} laser engraver. This plugin supports " +
                "the 3D printers only.",
            _ => null,
        };

        if (misconfiguration is not null)
        {
            logger.LogWarning("{Message}", misconfiguration);
        }
        else
        {
            logger.LogWarning("The printer connection failed: {Reason} Reconnecting with backoff.", reason);
        }

        lock (healthGate)
        {
            connected = false;
            notConfiguredReason = misconfiguration;
            condition = misconfiguration is null
                ? $"No connection to the printer at {config!.Endpoint}: {reason}"
                : null;
        }

        if (isLeader && await StillOwnsLeaseAsync(ct).ConfigureAwait(false))
        {
            await MarkOfflineAsync(ct).ConfigureAwait(false);
        }

        return misconfiguration is not null;
    }

    private async Task MarkOfflineAsync(CancellationToken ct)
    {
        foreach (var sourceId in onlineDevices.Concat(unverifiedDevices).ToList())
        {
            try
            {
                await host.DeviceEvents.DeviceAvailabilityChangedAsync(sourceId, false, ct).ConfigureAwait(false);
                onlineDevices.Remove(sourceId);
                unverifiedDevices.Remove(sourceId);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not mark {SourceId} offline.", sourceId);
            }
        }
    }

    private async Task<bool> TryPromoteAsync(CancellationToken ct)
    {
        if (isLeader)
        {
            return true;
        }

        if (ownership is not null)
        {
            try
            {
                lease = await ownership.TryAcquireAsync(config!.LeaseResourceId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Acquiring the printer connection lease failed; retrying as a follower.");
                lease = null;
            }

            if (lease is null)
            {
                following = true;
                return false;
            }
        }

        announced.Clear();
        published.Clear();
        onlineDevices.Clear();
        unverifiedDevices.Clear();
        unverifiedDevices.UnionWith(BambuDevices.EveryPossible(config!.Serial));
        lock (healthGate)
        {
            connected = false;
            condition = null;
            notConfiguredReason = null;
        }

        isLeader = true;
        following = false;
        return true;
    }

    private async Task<bool> StillOwnsLeaseAsync(CancellationToken ct)
    {
        if (lease is null)
        {
            return true;
        }

        try
        {
            return await lease.IsStillOwnedAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The lease probe threw; treating that as a lost lease.");
            return false;
        }
    }

    private async Task StepDownAsync()
    {
        following = true;
        current = null;
        await ReleaseLeaseAsync().ConfigureAwait(false);
    }

    private async Task ReleaseLeaseAsync()
    {
        isLeader = false;
        var held = Interlocked.Exchange(ref lease, null);
        if (held is null)
        {
            return;
        }

        try
        {
            await held.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Releasing the printer connection lease threw.");
        }
    }

    private async Task TeardownAsync()
    {
        var context = AssemblyLoadContext.GetLoadContext(typeof(BambuLabPlugin).Assembly);
        var handler = Interlocked.Exchange(ref unloadHandler, null);
        if (context is not null && handler is not null)
        {
            context.Unloading -= handler;
        }

        var open = link;
        link = null;
        if (open is not null)
        {
            await open.DisposeAsync().ConfigureAwait(false);
        }

        await ReleaseLeaseAsync().ConfigureAwait(false);
    }

    private TimeSpan NextBackoff()
    {
        var exponent = Math.Min(failedAttempts, 16);
        failedAttempts++;
        return Backoff(TimeSpan.FromTicks(ReconnectBackoffMin.Ticks << exponent));
    }

    private TimeSpan Backoff(TimeSpan baseDelay)
    {
        var ceiling = ReconnectBackoffMax / (1 + BackoffJitter);
        return Jitter(baseDelay < ceiling ? baseDelay : ceiling, BackoffJitter);
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static TimeSpan Jitter(TimeSpan interval, double fraction) =>
        interval + TimeSpan.FromMilliseconds(
            RandomNumberGenerator.GetInt32(0, (int)(interval.TotalMilliseconds * fraction) + 1));

    private static void CancelQuietly(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Bambu Lab plugin instance {InstanceId} is not configured yet: {Problem}")]
    private static partial void LogNotConfigured(ILogger logger, Guid instanceId, string? problem);

    [LoggerMessage(Level = LogLevel.Information, Message = "Bambu Lab plugin {InstanceId} starting for printer {Serial} at {Endpoint}.")]
    private static partial void LogStarting(ILogger logger, Guid instanceId, string serial, string endpoint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The printer rejected the '{Command}' command: {Reason}")]
    private static partial void LogCommandRejected(ILogger logger, string command, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Publishing the printer's state failed; trying again: {Reason}")]
    private static partial void LogPublishFailed(ILogger logger, string reason);

    private readonly record struct WorkItem(WorkKind Kind, JsonObject? Report, string? Reason);

    private sealed class PumpState(DateTimeOffset connectedAt, TimeSpan leaseProbeInterval)
    {
        public DateTimeOffset ConnectedAt { get; } = connectedAt;

        public DateTimeOffset LastReportAt { get; set; } = connectedAt;

        public DateTimeOffset LeaseCheckAt { get; set; } = connectedAt + leaseProbeInterval;

        public DateTimeOffset PublishAllowedAt { get; set; } = connectedAt;

        public bool Dirty { get; set; }

        public bool HasFullState { get; set; }
    }
}
