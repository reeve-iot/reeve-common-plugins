using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.UniFiProtect.Protocol;

namespace Reeve.Plugins.UniFiProtect;

public sealed partial class UniFiProtectPlugin
{
    private const int InboxCapacity = 4096;

    internal TimeSpan StreamKeepAlive { get; init; } = ProtectSocket.KeepAlive;

    private readonly Dictionary<ProtectDeviceRef, DeviceEntry> _devices = [];
    private readonly Dictionary<ProtectDeviceRef, bool> _reportedOnline = [];
    private readonly ProtectEventTracker _events;
    private string? _version;
    private volatile ChannelWriter<Inbound>? _inbox;

    private sealed class DeviceEntry(JsonObject state)
    {
        public JsonObject State { get; set; } = state;
        public string? DeclaredAs { get; set; }
    }

    private abstract record Inbound;

    private sealed record DeviceMessage(JsonObject Message) : Inbound;

    private sealed record EventMessage(JsonObject Message) : Inbound;

    private sealed record Tick : Inbound;

    private sealed record Resync(TaskCompletionSource Done) : Inbound;

    private async Task ServeAsync(
        ProtectConfiguration configuration, IPluginConnectionLease? lease, CancellationToken held)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(held);
        var live = session.Token;
        await _api!.GetApplicationVersionAsync(live).ConfigureAwait(false);
        var inbox = Channel.CreateBounded<Inbound>(new BoundedChannelOptions(InboxCapacity) { SingleReader = true });
        var trust = _host.TryGet<IHostTlsTrust>()?.ValidationCallback;
        var devicesOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eventsOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = new List<Task>
        {
            ProtectSocket.RunAsync("devices", configuration, trust, _clock, StreamKeepAlive, () => devicesOpen.TrySetResult(),
                message => inbox.Writer.WriteAsync(new DeviceMessage(message), live), live),
            ProtectSocket.RunAsync("events", configuration, trust, _clock, StreamKeepAlive, () => eventsOpen.TrySetResult(),
                message => inbox.Writer.WriteAsync(new EventMessage(message), live), live),
        };

        try
        {
            await FirstOfAsync([Task.WhenAll(devicesOpen.Task, eventsOpen.Task), .. workers]).ConfigureAwait(false);
            _events.ForgetMotion();
            await BootstrapAsync(live).ConfigureAwait(false);
            _inbox = inbox.Writer;
            workers.Add(TickAsync(inbox.Writer, live));
            workers.Add(PumpAsync(configuration, inbox.Reader, live));
            workers.Add(ProbeLeaseAsync(lease, live));
            ReportConnected(configuration);
            await FirstOfAsync(workers).ConfigureAwait(false);
        }
        finally
        {
            _inbox = null;
            inbox.Writer.TryComplete();
            await session.CancelAsync().ConfigureAwait(false);
            await SettleAsync(workers).ConfigureAwait(false);
            while (inbox.Reader.TryRead(out var pending))
            {
                (pending as Resync)?.Done.TrySetException(ResyncInterrupted());
            }
        }
    }

    private static async Task FirstOfAsync(IReadOnlyList<Task> tasks)
        => await (await Task.WhenAny(tasks).ConfigureAwait(false)).ConfigureAwait(false);

    private static async Task SettleAsync(IEnumerable<Task> workers)
        => await Task.WhenAll(workers).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    private async Task TickAsync(ChannelWriter<Inbound> inbox, CancellationToken live)
    {
        using var timer = new PeriodicTimer(CameraMotionReporting.RepeatEvery, _clock);
        while (await timer.WaitForNextTickAsync(live).ConfigureAwait(false))
        {
            await inbox.WriteAsync(new Tick(), live).ConfigureAwait(false);
        }
    }

    private async Task ProbeLeaseAsync(IPluginConnectionLease? lease, CancellationToken live)
    {
        if (lease is null)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, live).ConfigureAwait(false);
            return;
        }

        using var timer = new PeriodicTimer(LeaseProbeInterval, _clock);
        while (await timer.WaitForNextTickAsync(live).ConfigureAwait(false))
        {
            if (!await IsStillHeldAsync(lease, live).ConfigureAwait(false))
            {
                throw new LeaseLostException();
            }
        }
    }

    private async Task PumpAsync(
        ProtectConfiguration configuration, ChannelReader<Inbound> inbox, CancellationToken live)
    {
        await foreach (var inbound in inbox.ReadAllAsync(live).ConfigureAwait(false))
        {
            switch (inbound)
            {
                case DeviceMessage device:
                    await ApplyDeviceMessageAsync(configuration, device.Message, live).ConfigureAwait(false);
                    break;
                case EventMessage occurred:
                    await ApplyEventMessageAsync(occurred.Message, live).ConfigureAwait(false);
                    break;
                case Tick:
                    await BeatAsync(live).ConfigureAwait(false);
                    break;
                case Resync resync:
                    await ResyncAsync(configuration, resync, live).ConfigureAwait(false);
                    break;
            }
        }
    }

    private async Task ResyncAsync(ProtectConfiguration configuration, Resync resync, CancellationToken live)
    {
        try
        {
            await BootstrapAsync(live).ConfigureAwait(false);
            ReportConnected(configuration);
            resync.Done.TrySetResult();
        }
        catch (Exception ex)
        {
            resync.Done.TrySetException(ex switch
            {
                OperationCanceledException => ResyncInterrupted(),
                ProtectApiException => ex,
                _ => new InvalidOperationException(FailureReason(configuration, ex), ex),
            });
            throw;
        }
    }

    private async Task BootstrapAsync(CancellationToken live)
    {
        var api = _api!;
        _version = await api.GetApplicationVersionAsync(live).ConfigureAwait(false);
        var listed = new Dictionary<ProtectDeviceRef, JsonObject>();
        foreach (var kind in ProtectDeviceKinds.All)
        {
            foreach (var device in await api.ListAsync(kind, live).ConfigureAwait(false))
            {
                if (Admit(kind, device) is { } admitted)
                {
                    listed[admitted] = device;
                }
            }
        }

        foreach (var gone in _devices.Keys.Where(known => !listed.ContainsKey(known)).ToList())
        {
            _devices.Remove(gone);
            _reportedOnline.Remove(gone);
            await _host.DeviceEvents.DeviceAvailabilityChangedAsync(gone.SourceId, false, live).ConfigureAwait(false);
        }

        foreach (var (device, state) in listed)
        {
            var entry = new DeviceEntry(state);
            _devices[device] = entry;
            await PublishAsync(device, entry, live).ConfigureAwait(false);
        }
    }

    private void ReportConnected(ProtectConfiguration configuration)
        => _link = new Link(LinkStatus.Connected,
            $"Connected to UniFi Protect {_version} at {configuration.BaseUri.Authority}: "
          + $"{Count(ProtectDeviceKind.Camera)} camera(s), {Count(ProtectDeviceKind.Light)} light(s), "
          + $"{Count(ProtectDeviceKind.Sensor)} sensor(s).");

    private bool IsReportedOffline(ProtectDeviceRef device)
        => _reportedOnline.TryGetValue(device, out var online) && !online;

    private int Count(ProtectDeviceKind kind) => _devices.Keys.Count(device => device.Kind == kind);

    private ProtectDeviceRef? Admit(ProtectDeviceKind kind, JsonObject device)
    {
        if (device.Text("id") is not { } id || !ProtectDeviceRef.IsUsableId(id))
        {
            return null;
        }

        if (kind == ProtectDeviceKind.Sensor && device.Child("featureFlags") is null)
        {
            LogSensorWithoutFeatures(_logger, ProtectProjection.Name(kind, device));
            return null;
        }

        return new ProtectDeviceRef(kind, id);
    }

    private async Task PublishAsync(ProtectDeviceRef device, DeviceEntry entry, CancellationToken live)
    {
        if (IsReportedOffline(device) && !ProtectProjection.Online(entry.State))
        {
            return;
        }

        var declaredAs = ProtectProjection.DescriptorKey(device.Kind, entry.State);
        if (!string.Equals(declaredAs, entry.DeclaredAs, StringComparison.Ordinal))
        {
            await _host.DeviceEvents.DeviceDiscoveredAsync(ProtectProjection.Discovered(device, entry.State), live)
                .ConfigureAwait(false);
            entry.DeclaredAs = declaredAs;
        }

        var motion = device.Kind == ProtectDeviceKind.Camera && ProtectProjection.Online(entry.State)
            && _events.HasMotion(device.Id);
        var canonical = ProtectProjection.Canonical(device, entry.State, motion, _clock.GetUtcNow());
        await _host.DeviceEvents.DeviceStateChangedAsync(device.SourceId, canonical, null, live).ConfigureAwait(false);
        if (!canonical.Online || !_reportedOnline.GetValueOrDefault(device))
        {
            await _host.DeviceEvents.DeviceAvailabilityChangedAsync(device.SourceId, canonical.Online, live)
                .ConfigureAwait(false);
            _reportedOnline[device] = canonical.Online;
        }
    }

    private async Task MarkUnavailableAsync(CancellationToken held)
    {
        try
        {
            var inMotion = _events.CamerasInMotion();
            _events.ForgetMotion();
            foreach (var cameraId in inMotion)
            {
                await MotionChangedAsync(cameraId, held).ConfigureAwait(false);
            }

            foreach (var device in _devices.Keys)
            {
                await _host.DeviceEvents.DeviceAvailabilityChangedAsync(device.SourceId, false, held).ConfigureAwait(false);
                _reportedOnline[device] = false;
            }
        }
        catch (Exception ex)
        {
            held.ThrowIfCancellationRequested();
            LogMarkUnavailableFailed(_logger, ex.Message);
        }
    }

    private async Task ApplyDeviceMessageAsync(
        ProtectConfiguration configuration, JsonObject message, CancellationToken live)
    {
        if (message.Child("item") is not { } item
            || ProtectDeviceKinds.FromModelKey(item.Text("modelKey")) is not { } kind)
        {
            return;
        }

        foreach (var id in Ids(item))
        {
            var device = new ProtectDeviceRef(kind, id);
            switch (message.Text("type"))
            {
                case "add":
                    await AddAsync(device, item, live).ConfigureAwait(false);
                    ReportConnected(configuration);
                    break;
                case "update" when _devices.TryGetValue(device, out var entry):
                    ProtectJson.MergeInto(entry.State, Addressed(item, id));
                    await PublishAsync(device, entry, live).ConfigureAwait(false);
                    break;
                case "remove" when _devices.Remove(device):
                    _reportedOnline.Remove(device);
                    ReportConnected(configuration);
                    await _host.DeviceEvents.DeviceRemovedAsync(device.SourceId, live).ConfigureAwait(false);
                    break;
            }
        }
    }

    private async Task AddAsync(ProtectDeviceRef device, JsonObject item, CancellationToken live)
    {
        var state = Addressed(item, device.Id);
        if (Admit(device.Kind, state) is null)
        {
            return;
        }

        var entry = new DeviceEntry(state);
        _devices[device] = entry;
        await PublishAsync(device, entry, live).ConfigureAwait(false);
    }

    private static List<string> Ids(JsonObject item)
    {
        var ids = item["id"] is JsonArray ? item.Texts("id") : item.Text("id") is { } single ? [single] : [];
        return ids.Where(ProtectDeviceRef.IsUsableId).ToList();
    }

    private static JsonObject Addressed(JsonObject item, string id)
    {
        var addressed = (JsonObject)item.DeepClone();
        addressed["id"] = id;
        return addressed;
    }

    private async Task ApplyEventMessageAsync(JsonObject message, CancellationToken live)
    {
        if (message.Text("type") is not ("add" or "update") || message.Child("item") is not { } item)
        {
            return;
        }

        var change = _events.Apply(item);
        foreach (var signal in change.Signals)
        {
            await ReportAsync(signal.CameraId, signal.Event, live).ConfigureAwait(false);
        }

        if (change.MotionChangedCameraId is { } cameraId)
        {
            await MotionChangedAsync(cameraId, live).ConfigureAwait(false);
        }
    }

    private async Task MotionChangedAsync(string cameraId, CancellationToken live)
    {
        var camera = new ProtectDeviceRef(ProtectDeviceKind.Camera, cameraId);
        if (!_devices.TryGetValue(camera, out var entry))
        {
            return;
        }

        await PublishAsync(camera, entry, live).ConfigureAwait(false);
        if (_events.HasMotion(cameraId))
        {
            await ReportMotionAsync(cameraId, live).ConfigureAwait(false);
        }
    }

    private async Task BeatAsync(CancellationToken live)
    {
        foreach (var cameraId in _events.ExpireStale())
        {
            await MotionChangedAsync(cameraId, live).ConfigureAwait(false);
        }

        foreach (var cameraId in _events.CamerasInMotion())
        {
            await ReportMotionAsync(cameraId, live).ConfigureAwait(false);
        }
    }

    private Task ReportMotionAsync(string cameraId, CancellationToken live)
        => IsReportedOffline(new ProtectDeviceRef(ProtectDeviceKind.Camera, cameraId))
            ? Task.CompletedTask
            : ReportAsync(cameraId, MotionHeartbeat(), live);

    private DeviceEventOccurredEvent MotionHeartbeat()
        => new(Guid.Empty, DeviceEventTypeTokens.CameraMotionDetected, new DeviceEventPayload(), _clock.GetUtcNow());

    private async Task ReportAsync(string cameraId, DeviceEventOccurredEvent occurred, CancellationToken live)
    {
        var camera = new ProtectDeviceRef(ProtectDeviceKind.Camera, cameraId);
        if (!_devices.ContainsKey(camera))
        {
            return;
        }

        await _host.DeviceEvents.DeviceEventOccurredAsync(camera.SourceId, occurred, null, occurred.OccurredAtUtc, live)
            .ConfigureAwait(false);
    }

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (_inbox is { } inbox)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await inbox.WriteAsync(new Resync(done), cancellationToken).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                throw ResyncInterrupted();
            }

            await done.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_ownership is { } ownership && _link.Status == LinkStatus.Standby)
        {
            await ownership.TriggerResyncOnHolderAsync(LeaseResource, cancellationToken).ConfigureAwait(false);
            return;
        }

        throw new InvalidOperationException(
            $"There is no connection to the UniFi Protect console, so nothing was read again: {GetHealth().Message}");
    }

    private static InvalidOperationException ResyncInterrupted()
        => new("The connection to the UniFi Protect console ended during the resync. The devices are read again when it reconnects.");

    [LoggerMessage(Level = LogLevel.Warning, Message = "The devices could not be reported unavailable: {Reason}")]
    private static partial void LogMarkUnavailableFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The console does not say what sensor {Sensor} can measure, so it is left out. Update UniFi Protect on the console.")]
    private static partial void LogSensorWithoutFeatures(ILogger logger, string sensor);
}
