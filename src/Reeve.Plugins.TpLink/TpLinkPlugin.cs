using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.Plugins.TpLink.Devices;
using Reeve.Plugins.TpLink.Discovery;
using Reeve.Plugins.TpLink.Protocol;

namespace Reeve.Plugins.TpLink;

public sealed partial class TpLinkPlugin : IInputPlugin, IPluginDiagnostics
{
    private const int MaxProblemsNamed = 3;

    private readonly Guid instanceId;
    private readonly IPluginHostServices host;
    private readonly ILogger logger;
    private readonly IPluginConnectionOwnership? ownership;
    private readonly IHttpEgress? egress;
    private readonly TpLinkConfig? config;
    private readonly string? configError;

    private readonly ConcurrentDictionary<string, DeviceWorker> workers = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim startOrStop = new(1, 1);
    private readonly SemaphoreSlim scanRequested = new(0, 1);
    private volatile IReadOnlyList<string> addressProblems = [];
    private CancellationTokenSource? lifetime;
    private HttpClient? http;
    private DeviceMemory? memory;
    private DeviceScanner? scanner;
    private Task? scanLoop;
    private long lastScanTicks;
    private readonly Dictionary<string, long> replacedInScan = new(StringComparer.Ordinal);
    private long scanNumber;
    private volatile string? limitProblem;
    private volatile bool started;

    public TpLinkPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
    {
        ArgumentNullException.ThrowIfNull(hostServices);
        this.instanceId = instanceId;
        host = hostServices;
        logger = hostServices.Logger;
        ownership = hostServices.TryGet<IPluginConnectionOwnership>();
        egress = hostServices.TryGet<IHttpEgress>();
        try
        {
            this.config = TpLinkConfig.Parse(config, logger);
        }
        catch (ArgumentException ex)
        {
            configError = ex.Message;
        }
    }

    public bool SupportsTypedCommands => true;

    internal Timings Timings { get; init; } = new();

    internal int MaxDevices { get; init; } = 128;

    internal int MaxSearchAnswers { get; init; } = 2048;

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    internal Func<IReadOnlyList<IPAddress>> Broadcasts { get; init; } = DeviceScanner.LocalBroadcasts;

    internal IReadOnlyCollection<DeviceWorker> Workers => [.. workers.Values];

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (config is null)
        {
            logger.LogWarning("[tplink] instance {InstanceId} does not start: {Problem}", instanceId, configError);
            return;
        }

        await startOrStop.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Start();
        }
        finally
        {
            startOrStop.Release();
        }
    }

    private void Start()
    {
        if (lifetime is not null)
        {
            return;
        }

        memory = new DeviceMemory(host.TryGet<IObjectStorageAccess>()?.Storage, instanceId, logger, Clock);
        scanner = new DeviceScanner(logger, Timings, Clock, MaxSearchAnswers);
        http = egress?.CreateHttpClient(new PluginHttpClientOptions { Timeout = Timings.Request });
        lifetime = new CancellationTokenSource();
        started = true;
        var token = lifetime.Token;
        scanLoop = Task.Run(() => RunScansAsync(token), CancellationToken.None);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        started = false;
        await startOrStop.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await EndAsync().ConfigureAwait(false);
        }
        finally
        {
            startOrStop.Release();
        }
    }

    private async Task EndAsync()
    {
        started = false;
        if (lifetime is not { } running)
        {
            return;
        }

        await running.CancelAsync().ConfigureAwait(false);
        if (scanLoop is not null)
        {
            await scanLoop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await Task.WhenAll(workers.Values.Select(worker => worker.DisposeAsync().AsTask())).ConfigureAwait(false);
        workers.Clear();
        lifetime = null;
        running.Dispose();
        http?.Dispose();
        http = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None).ConfigureAwait(false);

    public Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        foreach (var worker in workers.Values)
        {
            worker.Resync();
        }

        RequestScan();
        return Task.CompletedTask;
    }

    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The TP-Link plugin accepts typed canonical commands only.");

    public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (config is null)
        {
            throw new InvalidOperationException($"The plugin is not running: {configError}");
        }

        if (!started)
        {
            throw new InvalidOperationException("The plugin is stopped, so the command was not sent.");
        }

        return workers.TryGetValue(deviceSourceId, out var worker)
            ? worker.SendAsync(command, cancellationToken)
            : throw new InvalidOperationException(
                "The device has not been found on the network since the plugin started, so the command was not sent.");
    }

    public PluginHealthReport GetHealth()
    {
        var now = Clock.GetUtcNow();
        if (config is null)
        {
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, configError, now);
        }

        if (!started)
        {
            return new PluginHealthReport(PluginHealthStatus.Unknown, "Not started.", now);
        }

        if (Volatile.Read(ref lastScanTicks) == 0)
        {
            return new PluginHealthReport(PluginHealthStatus.Unknown, "Looking for devices.", now);
        }

        var known = workers.Values.ToList();
        var problems = addressProblems
            .Concat(limitProblem is { } limit ? [limit] : [])
            .Concat(known.Where(worker => worker.Problem is not null).Select(worker => $"{worker.Name}: {worker.Problem}")).ToList();
        if (problems.Count == 0)
        {
            return new PluginHealthReport(
                PluginHealthStatus.Healthy,
                known.Count == 0
                    ? "No TP-Link device was found. List the device addresses when a broadcast does not reach them."
                    : $"{known.Count} devices known, {known.Count(worker => worker.Leads)} served by this replica",
                now);
        }

        var more = problems.Count > MaxProblemsNamed ? $" And {problems.Count - MaxProblemsNamed} more." : string.Empty;
        return new PluginHealthReport(PluginHealthStatus.Degraded, string.Join(" ", problems.Take(MaxProblemsNamed)) + more, now);
    }

    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct)
    {
        IReadOnlyDictionary<string, object?> data = new Dictionary<string, object?>
        {
            ["knownDeviceCount"] = workers.Count,
            ["servedDeviceCount"] = workers.Values.Count(worker => worker.Leads),
            ["onlineDeviceCount"] = workers.Values.Count(worker => worker.Online),
            ["lastScanAt"] = Volatile.Read(ref lastScanTicks) is > 0 and var ticks ? new DateTimeOffset(ticks, TimeSpan.Zero).ToString("O") : null,
            ["protocols"] = string.Join(", ", workers.Values.GroupBy(worker => worker.Speech).OrderBy(group => group.Key).Select(group => $"{group.Key}: {group.Count()}")),
            ["models"] = string.Join(", ", workers.Values.Select(worker => worker.Model).Order(StringComparer.Ordinal)),
        };
        return Task.FromResult(data);
    }

    private async Task RunScansAsync(CancellationToken cancellationToken)
    {
        try
        {
            foreach (var device in await memory!.LoadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (config!.Searches || config.Addresses.Contains(device.EndPoint.Address.ToString()))
                {
                    Serve(FoundAnswers.Of(device), remembered: true);
                }
            }

            while (true)
            {
                await ScanOnceAsync(cancellationToken).ConfigureAwait(false);
                await Task.Delay(Timings.ShortestScanGap, Clock, cancellationToken).ConfigureAwait(false);
                await WaitForScanAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task WaitForScanAsync(CancellationToken cancellationToken)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await Task.WhenAny(scanRequested.WaitAsync(either.Token), Task.Delay(config!.ScanInterval, Clock, either.Token)).ConfigureAwait(false);
        await either.CancelAsync().ConfigureAwait(false);
    }

    private async Task ScanOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            var problems = new List<string>();
            var listed = new List<(string Entry, IReadOnlyList<IPAddress> Addresses)>();
            foreach (var entry in config!.Addresses)
            {
                var addresses = await ResolveAsync(entry, cancellationToken).ConfigureAwait(false);
                listed.Add((entry, addresses));
                if (addresses.Count == 0)
                {
                    problems.Add($"{entry}: the name could not be resolved.");
                }
            }

            var targets = listed.SelectMany(entry => entry.Addresses).Concat(config.Searches ? Broadcasts() : []).Distinct().ToList();
            var (found, isComplete) = await scanner!.ScanAsync(targets, cancellationToken).ConfigureAwait(false);
            await AdmitAsync(isComplete ? found : [.. found.Where(answers => answers.Klaps.Count > 0)], listed.SelectMany(entry => entry.Addresses).ToHashSet()).ConfigureAwait(false);

            var answered = found.SelectMany(answers => answers.All).Select(device => device.EndPoint.Address).ToHashSet();
            problems.AddRange(listed
                .Where(entry => entry.Addresses.Count > 0 && !entry.Addresses.Any(address => answered.Contains(address) || IsServedAt(address)))
                .Select(entry => $"{entry.Entry}: no TP-Link device answered."));
            addressProblems = isComplete
                ? problems
                : [$"The last search was cut off after {MaxSearchAnswers} answers, so no device without a login is taken from it. Look for the source of the answers."];
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[tplink] looking for devices failed; the next search tries again.");
        }

        Volatile.Write(ref lastScanTicks, Clock.GetUtcNow().UtcTicks);
    }

    private bool IsServedAt(IPAddress address) => workers.Values.Any(worker => worker.Online && worker.Address.Equals(address));

    private static async Task<IReadOnlyList<IPAddress>> ResolveAsync(string entry, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(entry, out var address))
        {
            return [address];
        }

        try
        {
            return await Dns.GetHostAddressesAsync(entry, AddressFamily.InterNetwork, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            return [];
        }
    }

    private async Task AdmitAsync(IReadOnlyList<FoundAnswers> found, HashSet<IPAddress> listed)
    {
        scanNumber++;
        foreach (var gone in replacedInScan.Keys.Except(found.Select(answers => answers.Any.SourceId)).ToList())
        {
            replacedInScan.Remove(gone);
        }

        var refused = 0;
        foreach (var answers in found
            .OrderByDescending(answers => workers.ContainsKey(answers.Any.SourceId))
            .ThenByDescending(answers => listed.Contains(answers.Any.EndPoint.Address))
            .ThenBy(answers => replacedInScan.GetValueOrDefault(answers.Any.SourceId)))
        {
            if (workers.TryGetValue(answers.Any.SourceId, out var known))
            {
                known.Update(answers);
            }
            else if (workers.Count < MaxDevices || await FreePlaceAsync().ConfigureAwait(false))
            {
                Serve(answers, remembered: false);
            }
            else
            {
                refused++;
            }
        }

        limitProblem = refused == 0 ? null : $"All {MaxDevices} places are taken; {refused} more devices answered and are not served.";
    }

    private async Task<bool> FreePlaceAsync()
    {
        if (workers.Values.FirstOrDefault(worker => worker.MayBeReplaced) is not { } unproven)
        {
            return false;
        }

        replacedInScan[unproven.SourceId] = scanNumber;
        workers.TryRemove(unproven.SourceId, out _);
        await unproven.DisposeAsync().ConfigureAwait(false);
        return true;
    }

    private void Serve(FoundAnswers answers, bool remembered)
    {
        if (workers.Count >= MaxDevices)
        {
            return;
        }

        var device = answers.Any;
        var worker = new DeviceWorker(
            device, remembered, Connect, host.DeviceEvents, ownership, memory!, RequestScan, Timings, config!.PollInterval, Clock, logger);
        workers[device.SourceId] = worker;
        worker.Update(answers);
        worker.Start();
        LogFound(logger, device.Model, device.EndPoint, device.Speech);
    }

    private IDeviceDialect Connect(FoundDevice device)
    {
        IDeviceLink link = device.Speech switch
        {
            DeviceSpeech.KasaTcp => new KasaTcpLink(device.EndPoint, Timings.Request, Clock),
            DeviceSpeech.Klap => new KlapLink(RequireHttp(), device.EndPoint, RequireAccount()),
            DeviceSpeech.Passthrough when !config!.AllowsOldTapoLogin => throw new TpLinkUnusableException(
                "The device offers only the old Tapo login, which hands the account password to whatever answers at its address. " +
                "Update its firmware, or turn on \"Allow the old Tapo login\"."),
            DeviceSpeech.Passthrough => new PassthroughLink(RequireHttp(), device.EndPoint, RequireAccount(), device.LoginVersion, Clock),
            _ => throw new TpLinkUnusableException(
                "The device offers no local login that this plugin supports. Turn on Third-Party Compatibility in the Tapo or Kasa app (Me, Third-Party Services)."),
        };
        return device.SpeaksKasa ? new KasaDialect(link) : new SmartDialect(link);
    }

    private HttpClient RequireHttp() =>
        http ?? throw new TpLinkUnusableException("The http.outbound permission is not granted, so this device cannot be reached. Grant it on the plugin's permissions page.");

    private TpLinkAccount RequireAccount() =>
        config!.Account ?? throw new TpLinkUnusableException("This device needs the e-mail and password of the TP-Link account it was set up with. Enter them in the plugin's settings.");

    private void RequestScan()
    {
        try
        {
            scanRequested.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[tplink] found {Model} at {EndPoint} ({Speech}).")]
    private static partial void LogFound(ILogger logger, string model, IPEndPoint endPoint, DeviceSpeech speech);
}
