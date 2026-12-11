using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Ble.Decoding;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginAbstractions.Views;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.ESPHome;

public sealed partial class ESPHomePlugin : IInputPlugin, IOutputPlugin, IPluginDiagnostics, IInstanceActionFlowProvider, IPluginViewProvider
{
    private const string StateKey = "state";

    private readonly Meter esphomeMeter;
    private readonly Counter<long> messagesTotal;
    private readonly Counter<long> bleDecodeFailuresTotal;

    private readonly Guid instanceId;
    private readonly IPluginHostServices hostServices;
    private readonly IPluginConnectionOwnership? ownership;
    private readonly ILogger logger;
    private readonly bool mdnsEnabled;
    private readonly int mdnsScanIntervalMinutes;
    private readonly bool exportUnknownDevices;
    private readonly ConcurrentDictionary<string, DeviceConnection> instanceConnections = new();
    private readonly ConcurrentDictionary<string, long> nodeAdvertisedAt = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> nodeConnectedAt = new(StringComparer.Ordinal);
    internal int MaxDiscoveredNodes { get; init; } = 256;
    internal TimeSpan StaleNodeAge { get; init; } = TimeSpan.FromMinutes(15);
    internal IReadOnlyCollection<string> GetConnectedNodeIds() => instanceConnections.Keys.ToArray();
    private readonly ConnectionLeaseRetry<NodeEndpoint> leaseRetry;
    private readonly EspHomeDiscoveryService discoveryService;
    private CancellationTokenSource? cts;
    private Task? discoveryLoop;

    private readonly ObjectStorageBindkeyStore bindkeyStore;
    private readonly ObjectStorageNodeKeyStore nodeKeyStore;
    private readonly EspHomeChannelNumbers channelNumbers;
    private readonly BleAdvertisementParser bleParser;
    private readonly IReadOnlyCollection<IInstanceActionFlow> instanceActionFlows;

    private readonly IReadOnlyList<StaticHost> staticHosts;

    public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows => instanceActionFlows;

    internal TimeSpan OwnershipFenceInterval { get; set; } = TimeSpan.FromSeconds(30);

    internal TimeSpan LeaseRetryInterval
    {
        get => leaseRetry.Interval;
        set => leaseRetry.Interval = value;
    }

    internal BleSensorTable BleSensors { get; init; } = new();

    internal TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(60);

    internal TimeSpan RedescribeTimeout { get; set; } = TimeSpan.FromSeconds(30);
    internal TimeSpan SwitchDumpWindow { get; set; } = TimeSpan.FromSeconds(3);

    public ESPHomePlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
        : this(instanceId, config, hostServices, [])
    {
    }

    internal ESPHomePlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices,
        IReadOnlyList<IBleDecoder> leadingDecoders)
    {
        this.instanceId = instanceId;
        this.hostServices = hostServices;
        this.ownership = hostServices.TryGet<IPluginConnectionOwnership>();
        this.logger = hostServices.Logger;
        leaseRetry = new ConnectionLeaseRetry<NodeEndpoint>(TryConnectAsync, logger, $"ESPHome:{instanceId}");
        mdnsEnabled = !config.TryGetValue("MdnsEnabled", out var me) || bool.Parse(me);
        mdnsScanIntervalMinutes = config.TryGetValue("MdnsScanIntervalMinutes", out var msi) && int.TryParse(msi, out var val) ? val : 5;
        exportUnknownDevices = config.TryGetValue("ExportUnknownDevices", out var eu) && bool.TryParse(eu, out var euv) && euv;
        staticHosts = ParseStaticHosts(config.TryGetValue("StaticHosts", out var sh) ? sh : null);

        discoveryService = new EspHomeDiscoveryService(hostServices, exportUnknownDevices);
        discoveryService.OnDeviceDiscovered += OnNodeAdvertisedAsync;

        var storage = hostServices.TryGet<IObjectStorageAccess>()?.Storage;
        bindkeyStore = new ObjectStorageBindkeyStore(storage, logger);
        nodeKeyStore = new ObjectStorageNodeKeyStore(storage, logger);
        channelNumbers = new EspHomeChannelNumbers(storage, logger);
        bleParser = new BleAdvertisementParser(
            [
                .. leadingDecoders,
                new MiBeaconDecoder(bindkeyStore, NullLogger<MiBeaconDecoder>.Instance),
                new BTHomeDecoder(),
            ],
            new BleDecodeFailureMetrics(this));
        instanceActionFlows = new IInstanceActionFlow[]
        {
            new ESPHomeSetBindkeyActionFlow(bindkeyStore),
            new ESPHomeRemoveBindkeyActionFlow(bindkeyStore),
            new EspHomeSetApiKeyActionFlow(nodeKeyStore, NotifyApiKeyChanged),
            new EspHomeRemoveApiKeyActionFlow(nodeKeyStore, NotifyApiKeyChanged),
        };

        esphomeMeter = new Meter(new MeterOptions("Reeve.Plugins.ESPHome")
        {
            Tags = [new KeyValuePair<string, object?>("instance_id", instanceId.ToString())]
        });
        messagesTotal = esphomeMeter.CreateCounter<long>("reeve_esphome_messages_total");
        bleDecodeFailuresTotal = esphomeMeter.CreateCounter<long>("reeve_esphome_ble_decode_failures_total");
        esphomeMeter.CreateObservableGauge("reeve_esphome_connections", () =>
        {
            var connections = instanceConnections.Values.ToList();
            var connected = connections.Count(c => c.IsConnected);
            var authFailed = connections.Count(c => c.IsAuthFailed);
            var keyRequired = connections.Count(c => !c.IsConnected && c.EncryptionStatus == ApiEncryptionStatus.KeyRequired);
            var keyRejected = connections.Count(c => !c.IsConnected && c.EncryptionStatus == ApiEncryptionStatus.KeyRejected);
            var disconnected = connections.Count - connected - authFailed - keyRequired - keyRejected;

            return new[]
            {
                new Measurement<int>(connected, new KeyValuePair<string, object?>(StateKey, "connected")),
                new Measurement<int>(authFailed, new KeyValuePair<string, object?>(StateKey, "auth_failed")),
                new Measurement<int>(keyRequired, new KeyValuePair<string, object?>(StateKey, "encryption_key_required")),
                new Measurement<int>(keyRejected, new KeyValuePair<string, object?>(StateKey, "encryption_key_rejected")),
                new Measurement<int>(disconnected, new KeyValuePair<string, object?>(StateKey, "disconnected"))
            };
        });
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = cts.Token;

        await bindkeyStore.HydrateAsync(token);

        foreach (var sh in staticHosts)
        {
            try
            {
                await ConnectToDeviceAsync(sh.NodeId, sh.Host, sh.Port, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "[ESPHome:{InstanceId}] Failed to start static-host connection to {Host}:{Port}", instanceId, sh.Host, sh.Port);
            }
        }

        if (mdnsEnabled)
        {
            discoveryLoop = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await discoveryService.DiscoverAsync(token);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogError(ex, "[ESPHome:{InstanceId}] Error in discovery loop", instanceId);
                    }
                    await Task.Delay(TimeSpan.FromMinutes(mdnsScanIntervalMinutes), token);
                }
            }, token);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (cts != null)
        {
            await cts.CancelAsync();
        }

        await leaseRetry.StopAsync();

        if (discoveryLoop != null)
        {
            try { await discoveryLoop; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { LogDiscoveryLoopStopFailed(logger, ex, instanceId); }
        }

        foreach (var connection in instanceConnections.Values)
        {
            await connection.DisposeAsync();
        }
        instanceConnections.Clear();
        nodeAdvertisedAt.Clear();
        nodeConnectedAt.Clear();
    }

    public PluginHealthReport GetHealth()
    {
        var connectedCount = instanceConnections.Values.Count(c => c is { IsConnected: true, IsInitialized: true });
        var authFailedCount = instanceConnections.Values.Count(c => c.IsAuthFailed);
        var keyRequiredCount = instanceConnections.Values.Count(c => c.EncryptionStatus == ApiEncryptionStatus.KeyRequired);
        var keyRejectedCount = instanceConnections.Values.Count(c => c.EncryptionStatus == ApiEncryptionStatus.KeyRejected);

        var status = PluginHealthStatus.Healthy;
        if (authFailedCount > 0) status = PluginHealthStatus.Degraded;
        else if (connectedCount < instanceConnections.Count) status = PluginHealthStatus.Degraded;

        var message = $"Connected: {connectedCount}/{instanceConnections.Count}, AuthFailed: {authFailedCount}";
        if (keyRequiredCount > 0) message += $", EncryptionKeyRequired: {keyRequiredCount}";
        if (keyRejectedCount > 0) message += $", EncryptionKeyRejected: {keyRejectedCount}";
        var keyUnavailableCount = instanceConnections.Values.Count(c => c.EncryptionStatus == ApiEncryptionStatus.KeyUnavailable);
        if (keyUnavailableCount > 0) message += $", EncryptionKeyUnavailable: {keyUnavailableCount}";

        return new PluginHealthReport(status, message, DateTimeOffset.UtcNow);
    }

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (mdnsEnabled)
        {
            await discoveryService.DiscoverAsync(cancellationToken);
        }
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
    {
        var parts = deviceSourceId.Split('/', 2);
        var nodeId = parts[0];
        var entityId = parts.Length > 1 ? parts[1] : null;

        if (entityId != EspHomeDiscoveryMapper.SwitchesEntityId)
        {
            throw new NotSupportedException(
                $"ESPHome takes raw commands only for switch channels; '{deviceSourceId}' accepts typed canonical commands only.");
        }

        if (instanceConnections.TryGetValue(nodeId, out var connection))
        {
            await connection.SendSwitchChannelCommandAsync(commandName, payloadJson, cancellationToken);
        }
        else if (ownership is not null)
        {
            await SendToHolderAsync(nodeId, deviceSourceId, ct =>
                ownership.SendDeviceCommandToHolderAsync(nodeId, deviceSourceId, commandName, payloadJson, ct), cancellationToken);
        }
        else
        {
            logger.LogWarning("[ESPHome:{InstanceId}] Device connection not found for {SourceId}", instanceId, deviceSourceId);
            throw new InvalidOperationException($"ESPHome device '{deviceSourceId}' is not connected on this replica.");
        }
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        var parts = deviceSourceId.Split('/', 2);
        var nodeId = parts[0];
        var entityId = parts.Length > 1 ? parts[1] : null;

        if (instanceConnections.TryGetValue(nodeId, out var connection))
        {
            await connection.SendTypedCommandAsync(entityId, command, cancellationToken);
        }
        else if (ownership is not null)
        {
            await SendToHolderAsync(nodeId, deviceSourceId, ct =>
                ownership.SendDeviceCommandToHolderAsync(nodeId, deviceSourceId, command, ct), cancellationToken);
        }
        else
        {
            logger.LogWarning("[ESPHome:{InstanceId}] Device connection not found for {SourceId}", instanceId, deviceSourceId);
            throw new InvalidOperationException($"ESPHome device '{deviceSourceId}' is not connected on this replica.");
        }
    }

    private static Task SendToHolderAsync(string nodeId, string deviceSourceId,
        Func<CancellationToken, Task> sendToHolder, CancellationToken cancellationToken) =>
        HolderCommand.SendAsync(sendToHolder, $"the connection to ESPHome node '{nodeId}'",
            $"the command for '{deviceSourceId}'", cancellationToken);

    public bool SupportsTypedCommands => true;

    public bool SupportsRedescribe => true;

    public async ValueTask<RedescribeResult> RedescribeDeviceAsync(string sourceId, RedescribeOptions options, CancellationToken ct)
    {
        var nodeId = sourceId.Split('/', 2)[0];
        if (!instanceConnections.TryGetValue(nodeId, out var connection))
            return ownership is null ? new RedescribeResult.Unreachable("ESPHome node is not connected.") : new RedescribeResult.NotOwner();
        if (!connection.IsInitialized)
            return ownership is null ? new RedescribeResult.Unreachable("ESPHome node is not ready.") : new RedescribeResult.NotOwner();
        try
        {
            return new RedescribeResult.Described(await connection.RefreshAndDescribeAsync(ct));
        }
        catch (TimeoutException ex)
        {
            return new RedescribeResult.Unreachable(ex.Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync(default);
        }
        finally
        {
            cts?.Dispose();
            esphomeMeter.Dispose();
        }
    }

    internal Meter MetricsMeter => esphomeMeter;

    internal readonly record struct StaticHost(string NodeId, string Host, int Port);

    internal static IReadOnlyList<StaticHost> ParseStaticHosts(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Array.Empty<StaticHost>();
        }

        var result = new List<StaticHost>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = raw.Split(HostListSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var entry in entries)
        {
            if (!TryParseHostPort(entry, out var host, out var port))
            {
                continue;
            }

            if (seen.Add(host))
            {
                result.Add(new StaticHost(host, host, port));
            }
        }

        return result;
    }

    private static readonly char[] HostListSeparators = { '\n', '\r', ',', ';' };

    private static bool TryParseHostPort(string entry, out string host, out int port)
    {
        host = string.Empty;
        port = 6053;
        var s = entry.Trim();
        if (s.Length == 0)
        {
            return false;
        }

        if (s[0] == '[')
        {
            var close = s.IndexOf(']');
            if (close < 0)
            {
                return false;
            }

            host = s.Substring(1, close - 1).Trim();
            var rest = s[(close + 1)..].TrimStart();
            if (rest.StartsWith(':') && (!int.TryParse(rest[1..], out port) || port <= 0 || port > 65535))
            {
                return false;
            }

            return host.Length > 0;
        }

        var idx = s.LastIndexOf(':');
        if (idx > 0 && idx < s.Length - 1 && s.IndexOf(':') == idx
            && int.TryParse(s[(idx + 1)..], out var p) && p > 0 && p <= 65535)
        {
            host = s[..idx].Trim();
            port = p;
        }
        else
        {
            host = s;
        }

        return host.Length > 0;
    }

    private bool IsStatic(string sourceId) =>
        staticHosts.Any(sh => string.Equals(sh.NodeId, sourceId, StringComparison.Ordinal));

    // mDNS answers are unauthenticated: anyone on the LAN can advertise many names. Discovered nodes count against a
    // cap, and when it is full a slot is freed only from a discovered node that never initialised and has not been
    // advertised for StaleNodeAge, so a one-off burst of fake names cannot lock real nodes out. Static nodes are
    // neither counted nor evicted.
    internal async Task OnNodeAdvertisedAsync(DiscoveredNode node)
    {
        var now = Environment.TickCount64;
        if (!instanceConnections.ContainsKey(node.SourceId) && !IsStatic(node.SourceId)
            && instanceConnections.Keys.Count(id => !IsStatic(id)) >= MaxDiscoveredNodes
            && !await EvictStaleDiscoveredNodeAsync(now))
        {
            logger.LogWarning("[ESPHome:{InstanceId}] Already connected to {Max} discovered nodes; ignoring the newly advertised node.", instanceId, MaxDiscoveredNodes);
            return;
        }

        nodeAdvertisedAt[node.SourceId] = now;
        await ConnectToDeviceAsync(node.SourceId, node.Host, node.Port, null, node.ApiEncryptionAdvertised, node.Name);
    }

    private async Task<bool> EvictStaleDiscoveredNodeAsync(long now)
    {
        var staleMs = (long)StaleNodeAge.TotalMilliseconds;
        foreach (var (id, connection) in instanceConnections)
        {
            if (IsStatic(id) || connection.IsInitialized) continue;
            if (now - nodeConnectedAt.GetValueOrDefault(id, now) < staleMs) continue;
            if (now - nodeAdvertisedAt.GetValueOrDefault(id, now) < staleMs) continue;
            if (!instanceConnections.TryRemove(KeyValuePair.Create(id, connection))) continue;

            nodeAdvertisedAt.TryRemove(id, out _);
            nodeConnectedAt.TryRemove(id, out _);
            LogDroppingUnhandshakenNode(logger, instanceId, id);
            await connection.DisposeAsync();
            return true;
        }

        return false;
    }

    internal async Task ConnectToDeviceAsync(string sourceId, string host, int port, string? password,
        bool? apiEncryptionAdvertised = null, string? advertisedName = null)
    {
        if (instanceConnections.TryGetValue(sourceId, out var existing))
        {
            if (existing.Address == (host, port))
            {
                if (apiEncryptionAdvertised is { } advertised) existing.SetEncryptionAdvertised(advertised);
                return;
            }

            // An answer carrying a known node id at another address is unauthenticated too. While the current
            // connection is up it stays; a node that really moved drops its old connection, and the next scan
            // that sees it re-homes it.
            if (existing.IsConnected)
            {
                logger.LogWarning("[ESPHome:{InstanceId}] {SourceId} is advertised at {Host}:{Port} but its connection to {OldHost}:{OldPort} is up; not moving it.",
                    instanceId, sourceId, host, port, existing.Address.Host, existing.Address.Port);
                return;
            }

            if (!instanceConnections.TryRemove(KeyValuePair.Create(sourceId, existing)))
            {
                return;
            }

            LogNodeMoved(logger, instanceId, sourceId, existing.Address.Host, existing.Address.Port, host, port);
            await existing.DisposeAsync();
        }

        var endpoint = new NodeEndpoint(host, port, password, apiEncryptionAdvertised, advertisedName);
        if (leaseRetry.TryUpdate(sourceId, endpoint))
        {
            return;
        }

        var token = cts!.Token;
        var connected = false;
        try
        {
            connected = await TryConnectAsync(sourceId, endpoint, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[ESPHome:{InstanceId}] Connecting {SourceId} failed; retrying.", instanceId, sourceId);
        }

        if (!connected)
        {
            leaseRetry.Schedule(sourceId, endpoint, token);
        }
    }

    private async Task<bool> TryConnectAsync(string sourceId, NodeEndpoint endpoint, CancellationToken ct)
    {
        if (instanceConnections.ContainsKey(sourceId))
        {
            return true;
        }

        var (host, port, password, apiEncryptionAdvertised, advertisedName) = endpoint;

        IPluginConnectionLease? lease = null;
        if (ownership is not null)
        {
            lease = await ownership.TryAcquireAsync(sourceId, ct);
            if (lease is null)
            {
                LogNoLease(logger, instanceId, sourceId);
                return false;
            }
        }

        var connection = new DeviceConnection(sourceId, host, port, password, hostServices, logger, lease,
            new NodeEncryption(ct => nodeKeyStore.GetKeyAsync(sourceId, ct), apiEncryptionAdvertised == true, advertisedName),
            bleParser, BleSensors, bindkeyStore, channelNumbers, HandshakeTimeout,
            IncrementMessageCounter, IncrementBleDecodeFailures,
            async (c, discoveryCt) =>
            {
                foreach (var device in c.DescribeEntities())
                {
                    if (device is DiscoveredUnknownDevice && !exportUnknownDevices)
                    {
                        continue;
                    }
                    await hostServices.DeviceEvents.DeviceDiscoveredAsync(device, discoveryCt);
                }
            });

        connection.RefreshTimeout = RedescribeTimeout;
        connection.SwitchDumpWindow = SwitchDumpWindow;

        if (lease is not null)
        {
            connection.EnableOwnershipFencing(OwnershipFenceInterval, () => EvictFencedConnectionAsync(sourceId, endpoint));
        }

        if (instanceConnections.TryAdd(sourceId, connection))
        {
            nodeConnectedAt[sourceId] = Environment.TickCount64;
            await connection.StartAsync(ct);
        }
        else
        {
            await connection.DisposeAsync();
        }

        return true;
    }

    internal async Task EvictFencedConnectionAsync(string sourceId, NodeEndpoint endpoint)
    {
        if (instanceConnections.TryRemove(sourceId, out var connection))
        {
            await connection.DisposeAsync();
            if (cts is { IsCancellationRequested: false })
            {
                leaseRetry.Schedule(sourceId, endpoint, cts.Token);
            }
        }
    }

    internal readonly record struct NodeEndpoint(string Host, int Port, string? Password,
        bool? ApiEncryptionAdvertised = null, string? AdvertisedName = null);

    internal void NotifyApiKeyChanged(string nodeId, bool keyRemoved)
    {
        var normalized = ObjectStorageNodeKeyStore.Normalize(nodeId);
        foreach (var connection in instanceConnections.Values)
        {
            if (ObjectStorageNodeKeyStore.Normalize(connection.SourceId) == normalized)
            {
                connection.ApplyEncryptionKeyChange(keyRemoved);
            }
        }
    }

    internal void IncrementMessageCounter(string direction, string type)
    {
        messagesTotal.Add(1, new KeyValuePair<string, object?>("direction", direction), new KeyValuePair<string, object?>("type", type));
    }

    internal void IncrementBleDecodeFailures() => bleDecodeFailuresTotal.Add(1);

    private sealed class BleDecodeFailureMetrics : IBleDecodeMetrics
    {
        private readonly ESPHomePlugin plugin;

        public BleDecodeFailureMetrics(ESPHomePlugin plugin) => this.plugin = plugin;

        public void RecordAdvertisement(string decoder, string result)
        {
            if (result == "error") plugin.IncrementBleDecodeFailures();
        }

        public void RecordDecryptionFailure(string vendor) { }
    }

    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct)
    {
        var connectedIds = instanceConnections.Values
            .Where(c => c.IsConnected)
            .Select(c => (object?)c.SourceId)
            .ToList();

        IReadOnlyDictionary<string, object?> data = new Dictionary<string, object?>
        {
            ["discoveredNodeCount"] = (object?)instanceConnections.Count,
            ["connectedNodeIds"] = (object?)connectedIds,
            ["lastDiscoveryAt"] = null,
        };

        return Task.FromResult(data);
    }

    private static readonly IReadOnlyCollection<PluginViewDescriptor> ViewDescriptors = new[]
    {
        new PluginViewDescriptor("observed", "Observed devices"),
        new PluginViewDescriptor("bindkeys", "Provisioned bindkeys"),
        new PluginViewDescriptor("api-keys", "API encryption keys"),
    };

    public IReadOnlyCollection<PluginViewDescriptor> Views => ViewDescriptors;

    public async Task<PluginViewContent?> BuildViewAsync(string viewId, CancellationToken ct) => viewId switch
    {
        "observed" => new PluginViewContent("Markdown", BuildObservedMarkdown()),
        "bindkeys" => new PluginViewContent("Markdown", BuildBindkeysMarkdown()),
        "api-keys" => new PluginViewContent("Markdown", await BuildApiKeysMarkdownAsync(ct)),
        _ => null,
    };

    private string BuildObservedMarkdown()
    {
        var observations = instanceConnections.Values.Select(c => c.GetObservation()).ToList();
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("Everything this ESPHome instance currently sees on **this replica**. Entities classified as");
        sb.AppendLine("*Unknown* are listed but not imported as devices unless *Export unknown devices* is enabled.");
        sb.AppendLine();

        if (observations.Count == 0)
        {
            sb.AppendLine("_No ESPHome nodes are connected on this replica right now._");
            return sb.ToString();
        }

        sb.AppendLine("### Nodes");
        sb.AppendLine("| Node | Name | Status |");
        sb.AppendLine("|---|---|---|");
        foreach (var o in observations.OrderBy(o => o.NodeId, StringComparer.Ordinal))
        {
            var status = StatusLabel(o);
            sb.AppendLine($"| `{EscapeCode(o.NodeId)}` | {Escape(o.NodeName ?? "—")} | {status} |");
        }
        sb.AppendLine();

        var entities = observations.SelectMany(o => o.Entities).ToList();
        sb.AppendLine("### Entities");
        if (entities.Count == 0)
        {
            sb.AppendLine("_No entities classified yet._");
        }
        else
        {
            sb.AppendLine("| Source ID | Name | Type | Imported |");
            sb.AppendLine("|---|---|---|---|");
            foreach (var e in entities)
            {
                var imported = e.IsUnknown ? "No — unmapped/unknown type" : "Yes";
                sb.AppendLine($"| `{EscapeCode(e.SourceId)}` | {Escape(e.FriendlyName)} | {e.TypeLabel} | {imported} |");
            }
        }
        sb.AppendLine();

        var candidates = observations.SelectMany(o => o.BleNeedsBindkey).ToList();
        if (candidates.Count > 0)
        {
            sb.AppendLine("### BLE peripherals awaiting a bindkey");
            sb.AppendLine("Encrypted MiBeacon sensors seen via the proxy that cannot be decoded until you provision");
            sb.AppendLine("their bindkey (use the *Set device bindkey* action with the MAC below).");
            sb.AppendLine();
            sb.AppendLine("| MAC | Name |");
            sb.AppendLine("|---|---|");
            foreach (var c in candidates.OrderBy(c => c.Mac, StringComparer.Ordinal))
            {
                sb.AppendLine($"| `{EscapeCode(c.Mac)}` | {Escape(c.Name ?? "—")} |");
            }
        }

        return sb.ToString();
    }

    private string BuildBindkeysMarkdown()
    {
        var macs = bindkeyStore.ListProvisionedAddresses();
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("BLE device addresses that currently have a provisioned bindkey (the key material itself is");
        sb.AppendLine("never shown). Use the *Set device bindkey* / *Remove device bindkey* actions to manage them.");
        sb.AppendLine();
        if (macs.Count == 0)
        {
            sb.AppendLine("_No bindkeys provisioned._");
            return sb.ToString();
        }
        sb.AppendLine("| # | Device address |");
        sb.AppendLine("|---|---|");
        var i = 1;
        foreach (var mac in macs)
        {
            sb.AppendLine($"| {i++} | `{EscapeCode(mac)}` |");
        }
        return sb.ToString();
    }

    internal static string StatusLabel(ConnectionObservation o)
    {
        if (o.IsAuthFailed) return "Auth failed";
        if (o.IsConnected) return o.IsEncrypted ? "Connected (encrypted)" : "Connected";
        return o.Encryption switch
        {
            ApiEncryptionStatus.KeyRequired => "Encryption key required",
            ApiEncryptionStatus.KeyRejected => "Encryption key rejected",
            ApiEncryptionStatus.NotEnabledOnNode => "Encryption not enabled on node",
            ApiEncryptionStatus.KeyUnavailable => "Encryption key unavailable",
            ApiEncryptionStatus.NodeMismatch => "A different node answers at this address",
            _ => "Disconnected",
        };
    }

    private async Task<string> BuildApiKeysMarkdownAsync(CancellationToken ct)
    {
        var nodes = await nodeKeyStore.ListNodesAsync(ct);
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("ESPHome nodes that have an API encryption key (the key itself is never shown). Use the");
        sb.AppendLine("*Set node API encryption key* / *Remove node API encryption key* actions to manage them.");
        sb.AppendLine();
        if (nodes.Count == 0)
        {
            sb.AppendLine("_No API encryption keys set._");
            return sb.ToString();
        }
        sb.AppendLine("| # | Node id |");
        sb.AppendLine("|---|---|");
        var i = 1;
        foreach (var node in nodes)
        {
            sb.AppendLine($"| {i++} | `{EscapeCode(node)}` |");
        }
        return sb.ToString();
    }

    internal static string TypeLabelOf(TypedDiscoveredDevice d)
    {
        var n = d.GetType().Name;
        if (n.StartsWith("Discovered", StringComparison.Ordinal)) n = n["Discovered".Length..];
        if (n.EndsWith("Device", StringComparison.Ordinal)) n = n[..^"Device".Length];
        return n.Length == 0 ? "Unknown" : n;
    }

    internal const int MaxViewTextLength = 80;
    internal const int MaxViewCodeLength = 200;

    // Values shown in views come from nodes, mDNS and BLE adverts. Text cells escape markdown and HTML so a crafted
    // name cannot add links, images, markup or new rows; code cells only need the delimiters neutralised.
    internal static string Escape(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var c in Truncate(s, MaxViewTextLength))
        {
            switch (c)
            {
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '&': sb.Append("&amp;"); break;
                case '\\' or '`' or '*' or '_' or '[' or ']' or '(' or ')' or '!' or '#' or '|' or '~':
                    sb.Append('\\').Append(c);
                    break;
                default: sb.Append(char.IsControl(c) ? ' ' : c); break;
            }
        }
        return sb.ToString();
    }

    internal static string EscapeCode(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var c in Truncate(s, MaxViewCodeLength))
        {
            switch (c)
            {
                case '`': sb.Append('\''); break;
                case '|': sb.Append("\\|"); break;
                default: sb.Append(char.IsControl(c) ? ' ' : c); break;
            }
        }
        return sb.ToString();
    }

    private static string Truncate(string s, int max) => s.Length > max ? s[..max] + "…" : s;

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Debug, Message = "[ESPHome:{InstanceId}] Discovery loop completed with error on stop")]
    private static partial void LogDiscoveryLoopStopFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Information, Message = "[ESPHome:{InstanceId}] Dropping discovered node {SourceId}: it never completed a handshake and is no longer advertised.")]
    private static partial void LogDroppingUnhandshakenNode(ILogger logger, Guid instanceId, string sourceId);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Information, Message = "[ESPHome:{InstanceId}] {SourceId} moved from {OldHost}:{OldPort} to {Host}:{Port}; reconnecting.")]
    private static partial void LogNodeMoved(ILogger logger, Guid instanceId, string sourceId, string oldHost, int oldPort, string host, int port);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Debug, Message = "[ESPHome:{InstanceId}] Device {SourceId} has no lease for this replica; not connecting.")]
    private static partial void LogNoLease(ILogger logger, Guid instanceId, string sourceId);
}

internal sealed partial class DeviceConnection : IAsyncDisposable
{
    private readonly string sourceId;
    private readonly string host;
    private readonly int port;
    private readonly string? password;
    private readonly IPluginHostServices hostServices;
    private readonly ILogger logger;
    private readonly ESPHomeApiClient client;
    private readonly IPluginConnectionLease? ownershipLease;
    private readonly BleAdvertisementParser bleParser;
    private readonly BleSensorTable bleSensors;
    private readonly ObjectStorageBindkeyStore bindkeyStore;
    private readonly Func<DeviceConnection, CancellationToken, Task> onDiscovered;
    private readonly Action<string, string> incrementMessageCounter;
    private readonly Action incrementBleDecodeFailures;
    private TimeSpan? fenceInterval;
    private Func<Task>? onLeaseLost;
    private CancellationTokenSource? fenceCts;
    private readonly TimeSpan handshakeTimeout;
    private int disposed;
    private volatile IReadOnlyDictionary<uint, IMessage> entities = new Dictionary<uint, IMessage>();
    private readonly ConcurrentDictionary<uint, IMessage> pendingEntities = new();
    private volatile SwitchChannels switchChannels = SwitchChannels.None;
    private volatile IReadOnlyDictionary<string, int> switchNumbers = new Dictionary<string, int>();
    private readonly EspHomeChannelNumbers channelNumbers;
    private readonly SemaphoreSlim entityRefreshLock = new(1, 1);
    private TaskCompletionSource? entityRefreshCompletion;
    private int listingActive;
    internal TimeSpan RefreshTimeout { get; set; } = TimeSpan.FromSeconds(30);
    internal TimeSpan SwitchDumpWindow { get; set; } = TimeSpan.FromSeconds(3);
    private readonly Lock switchDumpLock = new();
    private (int Generation, long StartedMs) switchDump = (-1, 0);
    private readonly ConcurrentDictionary<uint, IMessage> states = new();
    private readonly ConcurrentDictionary<(int Generation, uint Key), byte> statesDumpedSinceConnect = new();
    private readonly ConcurrentDictionary<string, TypedDiscoveredDevice> deviceRegistry = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> bleLastSeen = new(StringComparer.Ordinal);
    private DeviceInfoResponse? deviceInfo;
    private Task unavailableReport = Task.CompletedTask;

    private const string MiServiceUuid = "0000fe95-0000-1000-8000-00805f9b34fb";
    private const uint RawAdvertisementsFeature = 1 << 5;
    private const uint RawAdvertisementsSubscription = 1;
    private readonly ConcurrentDictionary<string, (ObservedBleCandidate Candidate, DateTimeOffset LastSeen)> bleNeedsBindkey = new(StringComparer.Ordinal);
    internal const int MaxBindkeyCandidates = 64;
    internal const int MaxEntitiesPerNode = 1024;
    internal const int MaxBleDevicesPerNode = BleSensorTable.DefaultCapacity;

    public string SourceId => sourceId;
    public (string Host, int Port) Address => (host, port);
    public bool IsConnected => client.IsConnected;
    public bool IsInitialized { get; private set; }
    public bool IsAuthFailed { get; private set; }
    public ApiEncryptionStatus EncryptionStatus => client.EncryptionStatus;
    public bool IsEncrypted => client.IsEncrypted;

    private readonly string? advertisedName;

    private string? NodeName => deviceInfo?.FriendlyName is { Length: > 0 } friendly ? friendly : deviceInfo?.Name ?? advertisedName;

    internal static string? ExpectedMacOf(string sourceId)
    {
        var digits = ESPHomeApiClient.NormalizeMac(sourceId);
        var separators = sourceId.Count(c => c is ':' or '-');
        return digits.Length == 12 && digits.Length + separators == sourceId.Length ? digits : null;
    }

    public void SetEncryptionAdvertised(bool advertised) => client.SetEncryptionAdvertised(advertised);

    public void ApplyEncryptionKeyChange(bool keyRemoved) => client.ApplyEncryptionKeyChange(keyRemoved);

    internal ConnectionObservation GetObservation()
    {
        var observed = deviceRegistry.Values
            .Select(d => new ObservedEntity(d.SourceId, d.FriendlyName, ESPHomePlugin.TypeLabelOf(d), d is DiscoveredUnknownDevice))
            .OrderBy(e => e.SourceId, StringComparer.Ordinal)
            .ToList();
        return new ConnectionObservation(
            sourceId,
            NodeName,
            IsConnected,
            IsAuthFailed,
            EncryptionStatus,
            IsEncrypted,
            observed,
            bleNeedsBindkey.Values.Select(v => v.Candidate).ToList());
    }

    private bool IsEncryptedMiBeaconWithoutKey(BluetoothAdvertisement adv)
    {
        if (!adv.ServiceData.TryGetValue(MiServiceUuid, out var data) || data.Length < 5)
        {
            return false;
        }
        var frameControl = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0, 2));
        var isEncrypted = (frameControl & 0x08) != 0;
        return isEncrypted && bindkeyStore.GetBindkey(adv.Address) is null;
    }

    public DeviceConnection(string sourceId, string host, int port, string? password, IPluginHostServices hostServices, ILogger logger, IPluginConnectionLease? ownershipLease,
        NodeEncryption encryption, BleAdvertisementParser bleParser, BleSensorTable bleSensors, ObjectStorageBindkeyStore bindkeyStore,
        EspHomeChannelNumbers channelNumbers, TimeSpan handshakeTimeout, Action<string, string> incrementMessageCounter, Action incrementBleDecodeFailures,
        Func<DeviceConnection, CancellationToken, Task> onDiscovered)
    {
        this.handshakeTimeout = handshakeTimeout;
        this.sourceId = sourceId;
        this.host = host;
        this.port = port;
        this.password = password;
        this.hostServices = hostServices;
        this.logger = logger;
        this.ownershipLease = ownershipLease;
        this.bleParser = bleParser;
        this.bleSensors = bleSensors;
        this.bindkeyStore = bindkeyStore;
        this.channelNumbers = channelNumbers;
        this.onDiscovered = onDiscovered;
        this.incrementMessageCounter = incrementMessageCounter;
        this.incrementBleDecodeFailures = incrementBleDecodeFailures;
        this.advertisedName = encryption.AdvertisedName;
        this.client = new ESPHomeApiClient(host, port, logger, encryption.Key, encryption.Advertised,
            ExpectedMacOf(sourceId));
        this.client.OnMessageReceived += HandleMessageAsync;
        this.client.OnAuthenticationFailed += () => IsAuthFailed = true;
        this.client.OnDisconnected += () =>
        {
            IsInitialized = false;
            if (Volatile.Read(ref disposed) == 0 && deviceInfo is not { HasDeepSleep: true })
            {
                Volatile.Write(ref unavailableReport, ReportUnavailableAsync(this.client.Generation));
            }
        };
        this.client.OnConnected += () =>
        {
            IsAuthFailed = false;
            foreach (var slot in statesDumpedSinceConnect.Keys)
            {
                if (slot.Generation < this.client.Generation) statesDumpedSinceConnect.TryRemove(slot, out _);
            }
            _ = bindkeyStore.HydrateAsync(CancellationToken.None);
        };
    }

    private async Task ReportUnavailableAsync(int lostGeneration)
    {
        foreach (var deviceSourceId in deviceRegistry.Keys)
        {
            if (client.Generation != lostGeneration) return;
            try
            {
                await hostServices.DeviceEvents.DeviceAvailabilityChangedAsync(deviceSourceId, false, default);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[ESPHome:{Host}] Could not report {SourceId} unavailable.", host, deviceSourceId);
            }
        }
    }

    public void EnableOwnershipFencing(TimeSpan interval, Func<Task> onLost)
    {
        fenceInterval = interval;
        onLeaseLost = onLost;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (fenceInterval is { } interval && ownershipLease is not null)
        {
            fenceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _ = FenceLoopAsync(interval, fenceCts.Token);
        }

        if (handshakeTimeout > TimeSpan.Zero)
        {
            _ = HandshakeWatchdogAsync(cancellationToken);
        }

        return client.StartAsync(cancellationToken);
    }

    private async Task HandshakeWatchdogAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(handshakeTimeout, ct);
                if (Volatile.Read(ref disposed) != 0)
                {
                    return;
                }

                if (client.IsConnected && !IsInitialized)
                {
                    logger.LogWarning("[ESPHome:{Host}] Connected but no entity listing after {Timeout}; dropping the socket to retry.", host, handshakeTimeout);
                    client.DropConnection();
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task FenceLoopAsync(TimeSpan interval, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(interval, ct);

                bool stillOwned;
                try
                {
                    stillOwned = await ownershipLease!.IsStillOwnedAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "[ESPHome:{Host}] Ownership probe failed; treating the lease as lost.", host);
                    stillOwned = false;
                }

                if (!stillOwned)
                {
                    logger.LogWarning("[ESPHome:{Host}] Ownership lease lost; disconnecting {SourceId} so a peer can reclaim it.", host, sourceId);
                    var onLost = onLeaseLost;
                    if (onLost is not null)
                    {
                        await onLost();
                    }
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[ESPHome:{Host}] Ownership fence loop failed.", host);
        }
    }

    private static bool SpeaksPlaintextAuth(HelloResponse hello) =>
        hello.ApiVersionMajor == 0 || (hello.ApiVersionMajor == 1 && hello.ApiVersionMinor < 15);

    private async Task HandleMessageAsync(IMessage message, int connectionGeneration, CancellationToken ct)
    {
        LogHandlingMessage(logger, host, message.GetType().Name);

        incrementMessageCounter("in", message.GetType().Name);

        switch (message)
        {
            case HelloResponse hello when !SpeaksPlaintextAuth(hello):
                await HandleKeyAuthenticatedHelloAsync(hello, ct);
                break;
            case HelloResponse:
#pragma warning disable CS0612
                await client.SendMessageAsync(new AuthenticationRequest { Password = password ?? "" }, ct);
                break;
            case AuthenticationResponse:
#pragma warning restore CS0612
                await client.SendMessageAsync(new DeviceInfoRequest(), ct);
                break;
            case DeviceInfoResponse m:
                await HandleDeviceInfoAsync(m, ct);
                break;
            case ListEntitiesBinarySensorResponse m: AddPendingEntity(m.Key, m); break;
            case ListEntitiesCoverResponse m: AddPendingEntity(m.Key, m); break;
            case ListEntitiesFanResponse m: AddPendingEntity(m.Key, m); break;
            case ListEntitiesLightResponse m: AddPendingEntity(m.Key, m); break;
            case ListEntitiesSensorResponse m: AddPendingEntity(m.Key, m); break;
            case ListEntitiesSwitchResponse m: AddPendingEntity(m.Key, m); break;
            case ListEntitiesTextSensorResponse m: AddPendingEntity(m.Key, m); break;
            case ListEntitiesClimateResponse m: AddPendingEntity(m.Key, m); break;
            case ListEntitiesLockResponse m: AddPendingEntity(m.Key, m); break;
            case ListEntitiesDoneResponse:
                await CompleteListingAsync(ct);
                break;
            case BinarySensorStateResponse m: await HandleStateAsync(m.Key, m, connectionGeneration, ct); break;
            case CoverStateResponse m: await HandleStateAsync(m.Key, m, connectionGeneration, ct); break;
            case FanStateResponse m: await HandleStateAsync(m.Key, m, connectionGeneration, ct); break;
            case LightStateResponse m: await HandleStateAsync(m.Key, m, connectionGeneration, ct); break;
            case SensorStateResponse m: await HandleStateAsync(m.Key, m, connectionGeneration, ct); break;
            case SwitchStateResponse m: await HandleStateAsync(m.Key, m, connectionGeneration, ct); break;
            case TextSensorStateResponse m: await HandleStateAsync(m.Key, m, connectionGeneration, ct); break;
            case ClimateStateResponse m: await HandleStateAsync(m.Key, m, connectionGeneration, ct); break;
            case LockStateResponse m: await HandleStateAsync(m.Key, m, connectionGeneration, ct); break;
            case BluetoothLERawAdvertisementsResponse m:
                await HandleRawAdvertisementsAsync(m, ct);
                break;
        }
    }

    private async Task HandleKeyAuthenticatedHelloAsync(HelloResponse hello, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(password))
        {
            logger.LogWarning("[ESPHome:{Host}] API {Major}.{Minor} does not accept an API password; the configured one is ignored.",
                host, hello.ApiVersionMajor, hello.ApiVersionMinor);
        }
        await client.SendMessageAsync(new DeviceInfoRequest(), ct);
    }

    private async Task HandleDeviceInfoAsync(DeviceInfoResponse m, CancellationToken ct)
    {
        deviceInfo = m;
        LogDeviceInfo(logger, host, m.Name, m.FriendlyName);
        if ((m.BluetoothProxyFeatureFlags & RawAdvertisementsFeature) != 0)
        {
            LogBluetoothProxyDetected(logger, host, m.BluetoothProxyFeatureFlags);
            await client.SendMessageAsync(new SubscribeBluetoothLEAdvertisementsRequest { Flags = RawAdvertisementsSubscription }, ct);
        }
        else if (m.BluetoothProxyFeatureFlags != 0)
        {
            logger.LogWarning("[ESPHome:{Host}] BT proxy firmware cannot send raw BLE advertisements (flags={Flags}); its BLE sensors are not read. Update the node to ESPHome 2023.6 or later.", host, m.BluetoothProxyFeatureFlags);
        }
        Volatile.Write(ref entityRefreshCompletion, null);
        Volatile.Write(ref listingActive, 1);
        pendingEntities.Clear();
        await client.SendMessageAsync(new ListEntitiesRequest(), ct);
    }

    private async Task HandleRawAdvertisementsAsync(BluetoothLERawAdvertisementsResponse m, CancellationToken ct)
    {
        foreach (var raw in m.Advertisements)
        {
            if (TryDecodeBleAdvert(raw, static a => EspHomeAdvertisementMapper.CarriesSensorServiceData(a.Data.Span)
                    ? EspHomeAdvertisementMapper.FromRaw(a) : null, out var rawAdv, out var rawData))
            {
                await HandleBleAdvertAsync(rawAdv, rawData, ct);
            }
        }
    }

    private void AddPendingEntity(uint key, IMessage entity)
    {
        if (Volatile.Read(ref listingActive) == 0)
        {
            LogEntityOutsideListingIgnored(logger, host);
            return;
        }

        if (GetObjectId(entity) is { Length: > 0 } objectId && !EspHomeDiscoveryMapper.IsValidObjectId(objectId))
        {
            logger.LogWarning("[ESPHome:{Host}] Skipped an entity whose object id is not a valid ESPHome object id.", host);
            return;
        }

        if (!pendingEntities.ContainsKey(key) && pendingEntities.Count >= MaxEntitiesPerNode)
        {
            logger.LogWarning("[ESPHome:{Host}] The node listed more than {Max} entities; dropping the connection.", host, MaxEntitiesPerNode);
            Volatile.Write(ref listingActive, 0);
            pendingEntities.Clear();
            client.DropConnection();
            return;
        }

        pendingEntities[key] = entity;
    }

    private async Task CompleteListingAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref listingActive, 0) == 0) return;

        var listed = pendingEntities.ToDictionary(pair => pair.Key, pair => pair.Value);
        foreach (var stale in states.Keys)
        {
            if (!listed.ContainsKey(stale)) states.TryRemove(stale, out _);
        }
        var numbers = await channelNumbers.ResolveAsync(
            sourceId, listed.Values.OfType<ListEntitiesSwitchResponse>().Select(e => e.ObjectId).Where(id => id.Length > 0), ct);
        entities = listed;
        switchNumbers = numbers;
        switchChannels = new SwitchChannels(listed.Values, numbers);
        LogEntityListingFinished(logger, host, listed.Count);

        if (Interlocked.Exchange(ref entityRefreshCompletion, null) is { } refresh)
        {
            DescribeEntities();
            refresh.TrySetResult();
            return;
        }

        IsInitialized = true;
        await onDiscovered(this, ct);
        await Volatile.Read(ref unavailableReport);
        await client.SendMessageAsync(new SubscribeStatesRequest(), ct);
    }

    private bool TryDecodeBleAdvert<T>(T message, Func<T, BluetoothAdvertisement?> map,
        [NotNullWhen(true)] out BluetoothAdvertisement? adv, [NotNullWhen(true)] out DeviceData? data)
    {
        adv = null;
        data = null;
        try
        {
            adv = map(message);
            if (adv is null) return false;
            data = bleParser.Parse(adv);
            return data is not null;
        }
        catch (Exception ex)
        {
            incrementBleDecodeFailures();
            LogBleAdvertisementDecodeFailed(logger, ex, host);
            return false;
        }
    }

    private async Task HandleBleAdvertAsync(BluetoothAdvertisement adv, DeviceData data, CancellationToken ct)
    {
        if (bleSensors.Merge(adv.Address, data) is not { } admitted)
        {
            if (IsEncryptedMiBeaconWithoutKey(adv))
            {
                bleNeedsBindkey[adv.Address] = (new ObservedBleCandidate(adv.Address, adv.Name), adv.Timestamp);
                if (bleNeedsBindkey.Count > MaxBindkeyCandidates)
                {
                    var oldest = bleNeedsBindkey.MinBy(kv => kv.Value.LastSeen);
                    bleNeedsBindkey.TryRemove(oldest);
                }
            }
            return;
        }

        var (merged, isNew) = admitted;

        bleNeedsBindkey.TryRemove(adv.Address, out _);

        var bleSourceId = $"{sourceId}/ble/{adv.Address}";
        bleLastSeen[bleSourceId] = Environment.TickCount64;

        if (isNew || merged.CapsGrew || !deviceRegistry.ContainsKey(bleSourceId))
        {
            var device = EspHomeBleCanonicalMapper.KeepAnnouncedSlots(
                EspHomeBleCanonicalMapper.ToDiscoveredDevice(bleSourceId, sourceId, data.FriendlyName ?? adv.Address, merged.Capabilities),
                deviceRegistry.GetValueOrDefault(bleSourceId));
            deviceRegistry[bleSourceId] = device;
            TrimBleDevices();
            await hostServices.DeviceEvents.DeviceDiscoveredAsync(device, ct);
        }

        var rawJson = EspHomeBleCanonicalMapper.ToRawStateJson(merged.Telemetry);
        await ProcessDeviceStateAsync(
            bleSourceId, rawJson, adv.Timestamp, new HashSet<string>(data.Telemetry.Keys, StringComparer.Ordinal), ct);
    }

    private void TrimBleDevices()
    {
        while (bleLastSeen.Count > MaxBleDevicesPerNode)
        {
            var oldest = bleLastSeen.MinBy(kv => kv.Value);
            if (!bleLastSeen.TryRemove(oldest)) continue;
            deviceRegistry.TryRemove(oldest.Key, out _);
        }
    }

    internal int BleDeviceCount => bleLastSeen.Count;

    private async Task HandleStateAsync(uint key, IMessage state, int connectionGeneration, CancellationToken ct)
    {
        var receivedAtUtc = DateTimeOffset.UtcNow;
        if (!entities.ContainsKey(key) && !pendingEntities.ContainsKey(key)) return;
        states[key] = state;

        if (!IsInitialized) return;

        if (!entities.TryGetValue(key, out var entity)) return;

        if (entity is ListEntitiesSwitchResponse)
        {
            await HandleSwitchStateAsync(key, connectionGeneration, receivedAtUtc, ct);
            return;
        }

        var objectId = GetObjectId(entity);
        if (objectId == null) return;

        var deviceSourceId = $"{sourceId}/{objectId}";
        var stateValue = GetStateValue(entity, state);
        var stateJson = JsonSerializer.Serialize(stateValue, ESPHomeJson.Default.Object);
        var isConnectDump = statesDumpedSinceConnect.TryAdd((connectionGeneration, key), 0);
        var reportedStateKeys = isConnectDump || stateValue is not IReadOnlyDictionary<string, object?> values
            ? EspHomeReportedKeys.None
            : new HashSet<string>(values.Keys, StringComparer.Ordinal);

        if (!deviceRegistry.ContainsKey(deviceSourceId))
        {
            var discovered = MapEntityToDevice(entity);
            if (discovered != null) deviceRegistry[deviceSourceId] = discovered;
        }

        await ProcessDeviceStateAsync(deviceSourceId, stateJson, receivedAtUtc, reportedStateKeys, ct);
    }

    private async Task HandleSwitchStateAsync(uint key, int connectionGeneration, DateTimeOffset receivedAtUtc, CancellationToken ct)
    {
        if (!switchChannels.TryGetNumber(key, out var number)) return;

        var deviceSourceId = EspHomeDiscoveryMapper.SwitchesSourceId(sourceId);
        var payload = switchChannels.StatePayload(states);
        var isConnectDump = statesDumpedSinceConnect.TryAdd((connectionGeneration, key), 0);
        var inDump = InSwitchDump(connectionGeneration);
        if (payload.Count < switchChannels.Count && (isConnectDump || inDump)) return;
        var stateJson = JsonSerializer.Serialize(payload, ESPHomeJson.Default.DictionaryStringObject);
        var reportedStateKeys = isConnectDump
            ? EspHomeReportedKeys.None
            : new HashSet<string>([SwitchChannels.KeyOf(number)], StringComparer.Ordinal);

        if (!deviceRegistry.ContainsKey(deviceSourceId)) DescribeEntities();

        await ProcessDeviceStateAsync(deviceSourceId, stateJson, receivedAtUtc, reportedStateKeys, ct);
    }

    private bool InSwitchDump(int connectionGeneration)
    {
        var now = Environment.TickCount64;
        lock (switchDumpLock)
        {
            if (switchDump.Generation != connectionGeneration) switchDump = (connectionGeneration, now);
            return now - switchDump.StartedMs < SwitchDumpWindow.TotalMilliseconds;
        }
    }

    private async Task ProcessDeviceStateAsync(
        string deviceSourceId, string stateJson, DateTimeOffset receivedAtUtc, IReadOnlySet<string>? reportedStateKeys, CancellationToken ct)
    {
        if (deviceRegistry.TryGetValue(deviceSourceId, out var discovered))
        {
            var canonical = EspHomeStateParser.Parse(
                discovered,
                id: Guid.Empty,
                sourceId: deviceSourceId,
                friendlyName: discovered.FriendlyName,
                rawPayload: stateJson,
                online: true,
                lastUpdateUtc: receivedAtUtc,
                reportedStateKeys: reportedStateKeys);

            if (canonical is not null)
            {
                await hostServices.DeviceEvents.DeviceStateChangedAsync(deviceSourceId, canonical, stateJson, ct);
                return;
            }
        }

        await hostServices.DeviceEvents.DeviceStateChangedAsync(deviceSourceId, stateJson, ct);
    }

    internal IReadOnlyList<TypedDiscoveredDevice> DescribeEntities()
    {
        if (deviceInfo is null) return [];

        var devices = EspHomeDiscoveryMapper.MapEntitiesToDevices(entities.Values, sourceId, NodeName, switchNumbers);
        foreach (var device in devices) deviceRegistry[device.SourceId] = device;
        return devices;
    }

    internal async Task<IReadOnlyList<TypedDiscoveredDevice>> RefreshAndDescribeAsync(CancellationToken ct)
    {
        await entityRefreshLock.WaitAsync(ct);
        try
        {
            if (!IsInitialized) throw new TimeoutException("ESPHome node is not ready.");
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref entityRefreshCompletion, completion);
            if (Interlocked.Exchange(ref listingActive, 1) == 0) pendingEntities.Clear();
            await client.SendMessageAsync(new ListEntitiesRequest(), ct);
            await completion.Task.WaitAsync(RefreshTimeout, ct);
            return DescribeEntities();
        }
        finally
        {
            entityRefreshLock.Release();
        }
    }

    private TypedDiscoveredDevice? MapEntityToDevice(IMessage entity) =>
        EspHomeDiscoveryMapper.MapEntityToDevice(entity, sourceId);

    private static string? GetObjectId(IMessage entity) => EspHomeDiscoveryMapper.GetObjectId(entity);

    private static Dictionary<string, object?>? GetStateValue(IMessage entity, IMessage state) => EspHomeStateValues.From(entity, state);

    public async Task SendSwitchChannelCommandAsync(string commandName, string payloadJson, CancellationToken ct)
    {
        if (!SwitchChannels.TryParseKey(commandName, out var number) || !switchChannels.TryGetEntity(number, out var entity))
            throw new InvalidOperationException($"ESPHome node '{sourceId}' has no switch channel '{commandName}'.");

        using var doc = JsonDocument.Parse(payloadJson);
        var root = doc.RootElement;
        var value = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("state", out var state) ? state : root;
        bool on;
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) on = value.GetBoolean();
        else if (value.ValueKind == JsonValueKind.String && value.GetString() is "ON" or "OFF") on = value.GetString() == "ON";
        else throw new InvalidOperationException($"The payload for '{commandName}' carries no on/off value.");

        await client.SendMessageAsync(new SwitchCommandRequest { Key = entity.Key, State = on }, ct);
        incrementMessageCounter("out", nameof(SwitchCommandRequest));
    }

    public async Task SendTypedCommandAsync(string? entityId, DeviceCommand command, CancellationToken cancellationToken)
    {
        if (entityId == EspHomeDiscoveryMapper.SwitchesEntityId)
        {
            foreach (var switchRequest in switchChannels.Translate(command))
            {
                await client.SendMessageAsync(switchRequest, cancellationToken);
                incrementMessageCounter("out", nameof(SwitchCommandRequest));
            }
            return;
        }

        var entity = entityId != null
            ? entities.Values.FirstOrDefault(e => GetObjectId(e) == entityId)
            : entities.Values.FirstOrDefault(e => e is ListEntitiesLightResponse or ListEntitiesSwitchResponse or ListEntitiesClimateResponse or ListEntitiesCoverResponse or ListEntitiesFanResponse or ListEntitiesLockResponse);
        if (entity == null) throw new InvalidOperationException($"ESPHome node '{sourceId}' has no entity '{entityId}'.");

        var request = EspHomeCommandTranslator.Translate(command, entity)
            ?? throw new InvalidOperationException($"ESPHome entity '{entityId}' cannot be commanded this way.");

        await client.SendMessageAsync(request, cancellationToken);
        incrementMessageCounter("out", request.GetType().Name);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        if (fenceCts is not null)
        {
            await fenceCts.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await client.DisposeAsync();
        if (ownershipLease is not null)
        {
            await ownershipLease.DisposeAsync();
        }

        fenceCts?.Dispose();
    }

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Debug, Message = "[ESPHome:{Host}] Handling {Message}")]
    private static partial void LogHandlingMessage(ILogger logger, string host, string message);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Information, Message = "[ESPHome:{Host}] Device info: {Name} ({Friendly})")]
    private static partial void LogDeviceInfo(ILogger logger, string host, string name, string friendly);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Information, Message = "[ESPHome:{Host}] BT proxy detected (flags={Flags}); subscribing to BLE advertisements.")]
    private static partial void LogBluetoothProxyDetected(ILogger logger, string host, uint flags);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Debug, Message = "[ESPHome:{Host}] Ignored an entity sent outside a listing.")]
    private static partial void LogEntityOutsideListingIgnored(ILogger logger, string host);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Information, Message = "[ESPHome:{Host}] Finished listing entities. Total: {Count}")]
    private static partial void LogEntityListingFinished(ILogger logger, string host, int count);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Debug, Message = "[ESPHome:{Host}] Dropped a BLE advertisement that failed to decode")]
    private static partial void LogBleAdvertisementDecodeFailed(ILogger logger, Exception exception, string host);
}

internal sealed record NodeEncryption(Func<CancellationToken, Task<byte[]?>> Key, bool Advertised, string? AdvertisedName);
