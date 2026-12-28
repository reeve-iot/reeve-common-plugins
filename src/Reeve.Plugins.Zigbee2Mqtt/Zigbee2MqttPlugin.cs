using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.Plugins.Shared.Mqtt;
using System.Text.Json;

namespace Reeve.Plugins.Zigbee2Mqtt;

public sealed partial class Zigbee2MqttPlugin : IInputPlugin, IPluginDiagnostics, IAdapterTelemetryIngestor
{
    private static readonly string BuildVersion =
        typeof(Zigbee2MqttPlugin).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion
        ?? typeof(Zigbee2MqttPlugin).Assembly.GetName().Version?.ToString()
        ?? "unknown";

    private readonly Guid instanceId;
    private readonly Zigbee2MqttSettings settings;
    private readonly IPluginHostServices host_services;
    private readonly ILogger logger;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly SemaphoreSlim _ingestLock = new(1, 1);
    private readonly Zigbee2MqttBridgeHealth bridgeHealth;
    private readonly MqttDeviceAvailability availability;
    private readonly Zigbee2MqttBrokerLink link;
    private readonly Zigbee2MqttDeviceInventory inventory;
    private readonly Zigbee2MqttStateReporter reporter;
    private readonly Zigbee2MqttTopicRouter router;
    private readonly Zigbee2MqttIngestLease ingestLease;

    private IMqttBroker? _broker;
    private IPluginConnectionOwnership? _ownership;
    private bool _disposed;

    public Zigbee2MqttPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
    {
        this.instanceId = instanceId;
        host_services = hostServices;
        logger = hostServices.Logger;
        var timeProvider = hostServices.TryGet<TimeProvider>() ?? TimeProvider.System;
        settings = Zigbee2MqttSettings.Read(config);
        bridgeHealth = new Zigbee2MqttBridgeHealth(settings);
        availability = new MqttDeviceAvailability(instanceId, hostServices, () => inventory!.GetKnownDeviceIds(), _ => true);
        link = new Zigbee2MqttBrokerLink(instanceId, settings, logger,
            ct => IngestExclusivelyAsync(availability.LinkLostAsync, ct),
            ct => IngestExclusivelyAsync(availability.LinkRestoredAsync, ct),
            ProcessMessageAsync);
        inventory = new Zigbee2MqttDeviceInventory(instanceId, hostServices, logger, timeProvider, settings.RemovalGracePeriod,
            link.UpdateSlashSubscriptionsAsync, availability);
        reporter = new Zigbee2MqttStateReporter(hostServices, inventory, availability);
        router = new Zigbee2MqttTopicRouter(settings, inventory, reporter, bridgeHealth, availability);
        ingestLease = new Zigbee2MqttIngestLease(instanceId, settings, logger, timeProvider,
            OpenIngestConnectionAsync, CloseIngestConnectionAsync, RemoveDevicesMissingPastGraceAsync);
    }

    internal TimeSpan LeaseRetryInterval
    {
        get => ingestLease.RetryInterval;
        init => ingestLease.RetryInterval = value;
    }

    internal TimeSpan LeaseProbeInterval
    {
        get => ingestLease.ProbeInterval;
        init => ingestLease.ProbeInterval = value;
    }

    private bool HoldsIngestLease => ingestLease.IsHeld;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _startLock.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (ingestLease.IsRunning) return;

            if (settings.ConfigurationError is not null)
            {
                logger.LogWarning("[Zigbee2Mqtt:{InstanceId}] This instance is not configured: {Problem}", instanceId, settings.ConfigurationError);
                return;
            }

            _broker = host_services.TryGet<IMqttBroker>() ?? new MqttNetBroker(host_services, instanceId);
            _ownership = host_services.TryGet<IPluginConnectionOwnership>()
                ?? throw new InvalidOperationException("Zigbee2Mqtt plugin requires a host that provides connection ownership.");

            LogStarting(logger, instanceId, BuildVersion);

            await ingestLease.StartAsync(_ownership, cancellationToken);
        }
        finally
        {
            _startLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _startLock.WaitAsync(cancellationToken);
        try
        {
            await ingestLease.StopAsync();
        }
        finally
        {
            _startLock.Release();
        }

        bridgeHealth.Stopped();
    }

    private async Task OpenIngestConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = link.Open(_broker!);
        inventory.RequestRediscovery();
        await link.SubscribeAndConnectAsync(connection, cancellationToken);
    }

    private async Task CloseIngestConnectionAsync()
    {
        var connection = link.Detach();
        try
        {
            if (connection is not null)
            {
                await connection.DisposeAsync();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Zigbee2Mqtt:{InstanceId}] The broker connection did not close cleanly.", instanceId);
        }

        await _ingestLock.WaitAsync();
        try
        {
            inventory.Forget();
            availability.ForgetAll();
            link.ForgetSlashSubscriptions();
        }
        finally
        {
            _ingestLock.Release();
        }

        bridgeHealth.Forget();
    }

    private Task RemoveDevicesMissingPastGraceAsync(CancellationToken cancellationToken) =>
        IngestExclusivelyAsync(inventory.RemoveDevicesMissingPastGraceAsync, cancellationToken);

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (!HoldsIngestLease && _ownership is { } ownership)
        {
            await ownership.TriggerResyncOnHolderAsync(Zigbee2MqttIngestLease.IngestResourceId, cancellationToken);
            return;
        }

        var connection = link.RequireConnected();
        inventory.RequestRediscovery();
        await link.ResubscribeBridgeDevicesAsync(connection, cancellationToken);
        LogResyncTriggered(logger, instanceId);
    }

    public bool SupportsRedescribe => true;

    public ValueTask<RedescribeResult> RedescribeDeviceAsync(string sourceId, RedescribeOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (options.Interview)
        {
            return ValueTask.FromResult<RedescribeResult>(new RedescribeResult.NotSupported("Zigbee2MQTT interview is not supported."));
        }

        if (!HoldsIngestLease && _ownership is not null)
        {
            return ValueTask.FromResult<RedescribeResult>(new RedescribeResult.NotOwner());
        }

        if (!inventory.HasBridgeDevicesSnapshot)
        {
            return ValueTask.FromResult<RedescribeResult>(new RedescribeResult.NotSupported("Zigbee2MQTT bridge/devices snapshot is not ready yet."));
        }

        if (availability.IsLinkDown)
        {
            return ValueTask.FromResult<RedescribeResult>(new RedescribeResult.Unreachable("The MQTT broker is not connected."));
        }

        if (availability.IsBridgeDown)
        {
            return ValueTask.FromResult<RedescribeResult>(new RedescribeResult.Unreachable("Zigbee2MQTT is offline."));
        }

        return ValueTask.FromResult<RedescribeResult>(inventory.TryGetLatestBridgeDevice(sourceId, out var device)
            ? new RedescribeResult.Described([device])
            : new RedescribeResult.Unreachable($"No retained bridge/devices entry is known for '{sourceId}'."));
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
    {
        if (!HoldsIngestLease && _ownership is { } ownership)
        {
            await ownership.SendDeviceCommandToHolderAsync(Zigbee2MqttIngestLease.IngestResourceId, deviceSourceId, commandName, payloadJson, cancellationToken);
            return;
        }

        await link.PublishSetAsync(deviceSourceId, payloadJson, cancellationToken);
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (!HoldsIngestLease && _ownership is { } ownership)
        {
            await ownership.SendDeviceCommandToHolderAsync(Zigbee2MqttIngestLease.IngestResourceId, deviceSourceId, command, cancellationToken);
            return;
        }

        if (!inventory.TryGetRegisteredDevice(deviceSourceId, out var discovered))
        {
            throw new KeyNotFoundException(
                $"No Zigbee2MQTT discovery record for '{deviceSourceId}'; the device's vendor keys are unknown, " +
                "so the canonical command cannot be translated to a /set payload.");
        }

        var wirePayload = Zigbee2MqttCommandTranslator.Translate(command, discovered);
        var payloadJson = JsonSerializer.Serialize(wirePayload, Zigbee2MqttJson.Default.IReadOnlyDictionaryStringObject);
        LogTypedCommandSent(logger, instanceId, deviceSourceId, command.DeviceType, payloadJson);

        await link.PublishSetAsync(deviceSourceId, payloadJson, cancellationToken);
    }

    public bool SupportsTypedCommands => true;

    public PluginHealthReport GetHealth()
    {
        var now = DateTimeOffset.UtcNow;
        if (settings.ConfigurationError is not null)
        {
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, settings.ConfigurationError, now);
        }

        if (!ingestLease.IsRunning)
        {
            return new PluginHealthReport(PluginHealthStatus.Unknown, bridgeHealth.Message ?? "Not started.", now);
        }

        if (!HoldsIngestLease)
        {
            return ingestLease.StandbyHealth
                ?? new PluginHealthReport(PluginHealthStatus.Unknown, "Waiting for the ingest lease.", now);
        }

        if (MqttHealth.Problem(link.Connection, settings.Host, settings.Port, settings.UseMqtt5) is { } problem)
        {
            return new PluginHealthReport(PluginHealthStatus.Degraded, problem, now);
        }

        return bridgeHealth.Current
            ?? new PluginHealthReport(PluginHealthStatus.Healthy, $"Connected to {settings.Host}:{settings.Port}.", now);
    }

    public async ValueTask DisposeAsync()
    {
        await _startLock.WaitAsync();
        try
        {
            _disposed = true;
            await ingestLease.StopAsync();
        }
        finally
        {
            _startLock.Release();
        }
    }

    private Task ProcessMessageAsync(string topic, string payload, bool retained, CancellationToken cancellationToken) =>
        IngestExclusivelyAsync(ct => router.RouteAsync(topic, payload, retained, ct), cancellationToken);

    private async Task IngestExclusivelyAsync(Func<CancellationToken, Task> ingestAsync, CancellationToken cancellationToken)
    {
        await _ingestLock.WaitAsync(cancellationToken);
        try
        {
            await ingestAsync(cancellationToken);
        }
        finally
        {
            _ingestLock.Release();
        }
    }

    public static (string EventType, Reeve.Contracts.DeviceEventPayload Payload) MapZ2MActionToEvent(string action) =>
        Zigbee2MqttPayloads.MapZ2MActionToEvent(action);

    public static (bool IsOnline, string State) ParseBridgeState(string payload) =>
        Zigbee2MqttPayloads.ParseBridgeState(payload);

    public static TypedDiscoveredDevice? ParseTypedDiscoveredDevice(JsonElement element) =>
        Zigbee2MqttDeviceClassifier.Parse(element);

    public static TypedDiscoveredDevice ClassifyAndMapDevice(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes) =>
        Zigbee2MqttDeviceClassifier.Classify(sourceId, friendlyName, sourceTopic, exposes);

    public static bool ParseOnline(string payload) => Zigbee2MqttPayloads.ParseOnline(payload);

    public static DateTimeOffset? TryParseLastSeen(string payload) => Zigbee2MqttPayloads.TryParseLastSeen(payload);

    public sealed class FlatExpose
    {
        public string? Type { get; set; }
        public string? Name { get; set; }
        public string? Property { get; set; }

        public string? Endpoint { get; set; }
        public string? Label { get; set; }
        public int Access { get; set; }
        public string? Unit { get; set; }
        public double? Min { get; set; }
        public double? Max { get; set; }
        public double? Step { get; set; }
        public IReadOnlyCollection<string>? Values { get; set; }
        public bool IsControllable => (Access & 2) == 2;
        public bool Consumed { get; set; }
    }

    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct)
    {
        var bridgeOnline = link.Connection is { IsConnected: true } && GetHealth().Status == PluginHealthStatus.Healthy;

        IReadOnlyDictionary<string, object?> data = new Dictionary<string, object?>
        {
            ["bridgeOnline"] = (object?)bridgeOnline,
            ["lastMessageAt"] = null,
            ["deviceCount"] = null,
            ["permitJoinActive"] = null,
        };

        return Task.FromResult(data);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[Zigbee2Mqtt:{InstanceId}] Starting plugin build {Version}.")]
    private static partial void LogStarting(ILogger logger, Guid instanceId, string version);

    [LoggerMessage(Level = LogLevel.Information, Message = "[Zigbee2Mqtt:{InstanceId}] Resync triggered — resubscribed to bridge/devices.")]
    private static partial void LogResyncTriggered(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[Zigbee2Mqtt:{InstanceId}] SendDeviceCommandAsync (typed): sourceId={SourceId}, deviceType={DeviceType}, payload={Payload}")]
    private static partial void LogTypedCommandSent(ILogger logger, Guid instanceId, string sourceId, DeviceType deviceType, string payload);
}

public sealed class MqttNotConnectedException(string message) : Exception(message);
