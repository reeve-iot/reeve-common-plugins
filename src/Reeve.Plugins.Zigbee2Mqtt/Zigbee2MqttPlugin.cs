using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.Plugins.Shared.Mqtt;
using Reeve.PluginAuthoring.Units;
using Reeve.PluginAuthoring.Values;

namespace Reeve.Plugins.Zigbee2Mqtt;

public sealed partial class Zigbee2MqttPlugin : IInputPlugin, IPluginDiagnostics, IAdapterTelemetryIngestor
{
    private const string EnergyKey = "energy";

    private const string CurrentKey = "current";

    private const string TargetHumidityKey = "target_humidity";
    private const string VoltageKey = "voltage";
    private const string BatteryLowName = "Battery Low";

    private const string StateKey = "state";
    private const string FriendlyNameKey = "friendly_name";
    private const string LocalTemperatureKey = "local_temperature";
    private const string OccupiedHeatingSetpointKey = "occupied_heating_setpoint";
    private const string PositionKey = "position";
    private const string WarningKey = "warning";
    private const string TemperatureKey = "temperature";
    private const string HumidityKey = "humidity";
    private const string PowerKey = "power";
    private const string ArmModeKey = "arm_mode";
    private const string BatteryLowKey = "battery_low";
    private const string OnlineState = "online";
    private const string StateLabel = "State";
    private const string StatePrefix = "state_";

    private static readonly string BuildVersion =
        typeof(Zigbee2MqttPlugin).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion
        ?? typeof(Zigbee2MqttPlugin).Assembly.GetName().Version?.ToString()
        ?? "unknown";

    internal const string IngestResourceId = "mqtt-ingest";

    private readonly Guid instanceId;
    private readonly string? host;
    private readonly string? configurationError;
    private readonly int port;
    private readonly string topicPrefix;
    private readonly string normalizedTopicPrefix;
    private readonly string? username;
    private readonly string? password;
    private readonly bool _useTls;
    private readonly bool _useMqtt5;
    private readonly string? _caFilePath;
    private readonly int? _commandExpirySeconds;
    private readonly IPluginHostServices host_services;
    private readonly ILogger logger;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _removalGracePeriod;
    private readonly SemaphoreSlim publishLock = new(1, 1);
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly SemaphoreSlim _ingestLock = new(1, 1);

    private readonly ConcurrentDictionary<string, TypedDiscoveredDevice> _deviceRegistry = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TypedDiscoveredDevice> _deviceAliases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _discoveryFingerprints = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _missingSince = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TypedDiscoveredDevice> _knownDevices = new(StringComparer.Ordinal);
    private ConcurrentDictionary<string, TypedDiscoveredDevice> _latestBridgeDevices = new(StringComparer.Ordinal);
    private int _hasBridgeDevicesSnapshot;
    private HashSet<string> _friendlyNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _slashSubscriptions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _invalidSlashNamesLogged = new(StringComparer.Ordinal);

    /// <summary>The most exposes read for one device; a definition with more is classified on the first ones.</summary>
    internal const int MaxExposesPerDevice = 1024;

    /// <summary>The most devices a bridge/devices snapshot may list; a longer snapshot is ignored whole.</summary>
    internal const int MaxDevicesPerSnapshot = 4096;

    /// <summary>
    /// The most devices an instance tracks. A snapshot refused as a mass removal still adds the devices it introduces,
    /// so without this bound a publisher could grow the device list with a stream of such snapshots.
    /// </summary>
    internal const int MaxKnownDevices = MaxDevicesPerSnapshot;

    private bool _knownDeviceLimitLogged;

    private const int MaxInvalidSlashNamesRemembered = 256;
    private int _forceRediscovery;
    private bool _massDeletionWarningLogged;

    private IMqttBroker? _broker;
    private IPluginConnectionOwnership? _ownership;
    private CancellationTokenSource? _lifetime;
    private Task? _leaseLoop;
    private volatile IPluginConnectionLease? _heldLease;
    private volatile IMqttConnection? _connection;
    private int _disposed;

    private volatile PluginHealthReport? _standbyHealth;
    private PluginHealthStatus? bridgeHealthStatus;
    private string? bridgeHealthMessage;
    private DateTimeOffset bridgeHealthCheckedAt = DateTimeOffset.UtcNow;

    public Zigbee2MqttPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
    {
        this.instanceId = instanceId;
        host_services = hostServices;
        logger = hostServices.Logger;
        _timeProvider = hostServices.TryGet<TimeProvider>() ?? TimeProvider.System;
        _removalGracePeriod = config.TryGetValue("RemovalGraceMinutes", out var grace) && int.TryParse(grace, out var minutes) && minutes > 0
            ? TimeSpan.FromMinutes(minutes)
            : TimeSpan.FromMinutes(10);

        host = ReadBrokerHost(config, out configurationError);
        topicPrefix = config.TryGetValue("TopicPrefix", out var tp) ? tp : "zigbee2mqtt";
        normalizedTopicPrefix = topicPrefix.Trim('/');
        username = config.TryGetValue("Username", out var u) && !string.IsNullOrWhiteSpace(u) ? u : null;
        password = config.TryGetValue("Password", out var pw) && !string.IsNullOrWhiteSpace(pw) ? pw : null;
        _useTls = config.TryGetValue("UseTls", out var tls) && bool.TryParse(tls, out var tlsVal) && tlsVal;
        _useMqtt5 = config.TryGetValue("UseMqtt5", out var m5) && bool.TryParse(m5, out var m5Val) && m5Val;
        _caFilePath = config.TryGetValue("CaFile", out var ca) && !string.IsNullOrWhiteSpace(ca) ? ca : null;
        port = config.TryGetValue("Port", out var p) && int.TryParse(p, out var portVal) ? portVal : (_useTls ? 8883 : 1883);
        _commandExpirySeconds = config.TryGetValue("CommandExpirySeconds", out var ce) && int.TryParse(ce, out var ceVal)
            ? (ceVal > 0 ? ceVal : null)
            : 60;
    }

    internal TimeSpan LeaseRetryInterval { get; init; } = TimeSpan.FromSeconds(10);

    internal TimeSpan LeaseProbeInterval { get; init; } = TimeSpan.FromSeconds(10);

    private bool HoldsIngestLease => _heldLease is not null;

    private static string? ReadBrokerHost(IReadOnlyDictionary<string, string> config, out string? error)
    {
        var raw = config.TryGetValue(Zigbee2MqttPluginFactory.HostKey, out var value) ? value?.Trim() : null;
        if (string.IsNullOrEmpty(raw))
        {
            error = $"{Zigbee2MqttPluginFactory.HostKey}: enter the address of the MQTT broker your Zigbee2MQTT bridge publishes to.";
            return null;
        }

        if (Uri.CheckHostName(raw) == UriHostNameType.Unknown)
        {
            error = $"{Zigbee2MqttPluginFactory.HostKey}: enter just the broker's address, with no mqtt://, port or path. The port goes in Port.";
            return null;
        }

        error = null;
        return raw is ['[', .., ']'] ? raw[1..^1] : raw;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _startLock.WaitAsync(cancellationToken);
        try
        {
            if (_leaseLoop is not null) return;

            if (configurationError is not null)
            {
                logger.LogWarning("[Zigbee2Mqtt:{InstanceId}] This instance is not configured: {Problem}", instanceId, configurationError);
                return;
            }

            _broker = host_services.TryGet<IMqttBroker>() ?? new MqttNetBroker(host_services, instanceId);
            _ownership = host_services.TryGet<IPluginConnectionOwnership>()
                ?? throw new InvalidOperationException("Zigbee2Mqtt plugin requires a host that provides connection ownership.");

            LogStarting(logger, instanceId, BuildVersion);

            var lifetime = new CancellationTokenSource();
            try
            {
                var lease = await TryTakeIngestLeaseAsync(cancellationToken);
                _lifetime = lifetime;
                _leaseLoop = Task.Run(() => MaintainIngestLeaseAsync(lease, lifetime.Token), CancellationToken.None);
            }
            catch
            {
                lifetime.Dispose();
                throw;
            }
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
            await StopIngestLeaseLoopAsync();
        }
        finally
        {
            _startLock.Release();
        }

        bridgeHealthMessage = "Stopped.";
        bridgeHealthCheckedAt = DateTimeOffset.UtcNow;
    }

    private async Task StopIngestLeaseLoopAsync()
    {
        var lifetime = _lifetime;
        var loop = _leaseLoop;
        _lifetime = null;
        _leaseLoop = null;
        if (lifetime is null || loop is null) return;

        await lifetime.CancelAsync();
        try
        {
            await loop;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Zigbee2Mqtt:{InstanceId}] The ingest lease loop ended with an error.", instanceId);
        }
        finally
        {
            lifetime.Dispose();
        }
    }

    private async Task<IPluginConnectionLease?> TryTakeIngestLeaseAsync(CancellationToken cancellationToken)
    {
        IPluginConnectionLease? lease;
        try
        {
            lease = await _ownership!.TryAcquireAsync(IngestResourceId, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[Zigbee2Mqtt:{InstanceId}] The MQTT ingest lease could not be acquired; retrying.", instanceId);
            _standbyHealth = Standby(PluginHealthStatus.Degraded,
                $"The ingest lease could not be checked ({ex.GetType().Name}); retrying.");
            return null;
        }

        if (lease is null)
        {
            _standbyHealth = Standby(PluginHealthStatus.Healthy,
                "Standby: this replica does not hold the ingest lease and holds no broker connection.");
            return null;
        }

        _heldLease = lease;
        _standbyHealth = null;
        try
        {
            await OpenIngestConnectionAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            await ReleaseIngestAsync(lease);
            if (cancellationToken.IsCancellationRequested) throw;
            logger.LogWarning(ex, "[Zigbee2Mqtt:{InstanceId}] The broker connection could not be opened; the ingest lease is released and taken again later.", instanceId);
            _standbyHealth = Standby(PluginHealthStatus.Unhealthy,
                $"Could not connect to the MQTT broker {host}:{port}: {ex.Message}");
            return null;
        }

        LogHoldsIngestLease(logger, instanceId, host, port);
        return lease;
    }

    private static PluginHealthReport Standby(PluginHealthStatus status, string message) =>
        new(status, message, DateTimeOffset.UtcNow);

    private async Task MaintainIngestLeaseAsync(IPluginConnectionLease? held, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                try
                {
                    if (held is null)
                    {
                        await Task.Delay(LeaseRetryInterval, _timeProvider, cancellationToken);
                        held = await TryTakeIngestLeaseAsync(cancellationToken);
                        continue;
                    }

                    await HoldIngestLeaseAsync(held, cancellationToken);
                    var lost = held;
                    held = null;
                    _standbyHealth = Standby(PluginHealthStatus.Healthy,
                        "Standby: this replica lost the ingest lease and holds no broker connection.");
                    await ReleaseIngestAsync(lost);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "[Zigbee2Mqtt:{InstanceId}] The ingest lease loop failed; it releases what it holds and retries.", instanceId);
                    _standbyHealth = Standby(PluginHealthStatus.Degraded,
                        $"The ingest lease loop failed ({ex.GetType().Name}); retrying.");
                    if (held is not null)
                    {
                        var failed = held;
                        held = null;
                        await ReleaseIngestAsync(failed);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (held is not null)
            {
                await ReleaseIngestAsync(held);
            }
        }
    }

    private async Task HoldIngestLeaseAsync(IPluginConnectionLease lease, CancellationToken cancellationToken)
    {
        using var lostOrStopped = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Lost);
        while (true)
        {
            try
            {
                await Task.Delay(LeaseProbeInterval, _timeProvider, lostOrStopped.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("[Zigbee2Mqtt:{InstanceId}] The MQTT ingest lease was lost; this replica closes its broker connection.", instanceId);
                return;
            }

            bool owned;
            try
            {
                owned = await lease.IsStillOwnedAsync(cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "[Zigbee2Mqtt:{InstanceId}] The MQTT ingest lease probe failed; treating the lease as lost.", instanceId);
                owned = false;
            }

            if (!owned)
            {
                logger.LogWarning("[Zigbee2Mqtt:{InstanceId}] The MQTT ingest lease is no longer held; this replica closes its broker connection.", instanceId);
                return;
            }

            await RemoveDevicesMissingPastGraceAsync(cancellationToken);
        }
    }

    private async Task RemoveDevicesMissingPastGraceAsync(CancellationToken cancellationToken)
    {
        await _ingestLock.WaitAsync(cancellationToken);
        try
        {
            var now = _timeProvider.GetUtcNow();
            foreach (var (id, since) in _missingSince.ToArray())
            {
                if (now - since >= _removalGracePeriod && _knownDevices.TryGetValue(id, out var known))
                    await TryRemoveDeviceAsync(known, cancellationToken);
            }
        }
        finally
        {
            _ingestLock.Release();
        }
    }

    private async Task OpenIngestConnectionAsync(CancellationToken cancellationToken)
    {
        var opts = new MqttConnectionOptions(
            Role: $"zigbee2mqtt-{instanceId:N}",
            Host: host!,
            Port: port,
            UseTls: _useTls,
            UseMqtt5: _useMqtt5,
            Username: username,
            Password: password,
            CaFilePath: _caFilePath);

        var connection = _broker!.Open(opts);
        _connection = connection;

        var prefix = normalizedTopicPrefix;
        Interlocked.Exchange(ref _forceRediscovery, 1);

        foreach (var filter in new[]
                 {
                     $"{prefix}/bridge/state",
                     $"{prefix}/bridge/devices",
                     $"{prefix}/bridge/event",
                     $"{prefix}/bridge/response/device/remove",
                     $"{prefix}/+",
                     $"{prefix}/+/availability",
                 })
        {
            await connection.SubscribeAsync(
                new MqttSubscription(filter, MqttReliability.AtLeastOnce,
                    (inbound, ct) => ProcessMessageAsync(inbound.Topic, inbound.Payload, inbound.Retain, ct)),
                cancellationToken);
        }

        await connection.ConnectAsync(cancellationToken);
    }

    private async Task ReleaseIngestAsync(IPluginConnectionLease lease)
    {
        _heldLease = null;
        var connection = _connection;
        _connection = null;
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
            ForgetIngestedState();
        }
        finally
        {
            _ingestLock.Release();
        }

        bridgeHealthStatus = null;
        bridgeHealthMessage = null;
        bridgeHealthCheckedAt = DateTimeOffset.UtcNow;

        try
        {
            await lease.DisposeAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Zigbee2Mqtt:{InstanceId}] The MQTT ingest lease could not be released; it expires on its own.", instanceId);
        }
    }

    private void ForgetIngestedState()
    {
        _deviceRegistry.Clear();
        _deviceAliases.Clear();
        _discoveryFingerprints.Clear();
        _missingSince.Clear();
        _knownDevices.Clear();
        Volatile.Write(ref _latestBridgeDevices, new ConcurrentDictionary<string, TypedDiscoveredDevice>(StringComparer.Ordinal));
        Volatile.Write(ref _hasBridgeDevicesSnapshot, 0);
        _friendlyNames = new HashSet<string>(StringComparer.Ordinal);
        _slashSubscriptions.Clear();
        _invalidSlashNamesLogged.Clear();
        _massDeletionWarningLogged = false;
        _knownDeviceLimitLogged = false;
    }

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (!HoldsIngestLease && _ownership is { } ownership)
        {
            await ownership.TriggerResyncOnHolderAsync(IngestResourceId, cancellationToken);
            return;
        }

        var connection = _connection;
        if (connection is null || !connection.IsConnected)
        {
            throw new MqttNotConnectedException("MQTT client is not connected.");
        }

        var prefix = normalizedTopicPrefix;
        var topic = $"{prefix}/bridge/devices";

        Interlocked.Exchange(ref _forceRediscovery, 1);
        await connection.UnsubscribeAsync(topic, cancellationToken);
        await connection.SubscribeAsync(
            new MqttSubscription(topic, MqttReliability.AtLeastOnce,
                (inbound, ct) => ProcessMessageAsync(inbound.Topic, inbound.Payload, inbound.Retain, ct)),
            cancellationToken);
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

        if (Volatile.Read(ref _hasBridgeDevicesSnapshot) == 0)
        {
            return ValueTask.FromResult<RedescribeResult>(new RedescribeResult.NotSupported("Zigbee2MQTT bridge/devices snapshot is not ready yet."));
        }

        return ValueTask.FromResult<RedescribeResult>(Volatile.Read(ref _latestBridgeDevices).TryGetValue(sourceId, out var device)
            ? new RedescribeResult.Described([device])
            : new RedescribeResult.Unreachable($"No retained bridge/devices entry is known for '{sourceId}'."));
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
    {
        if (!HoldsIngestLease && _ownership is { } ownership)
        {
            await ownership.SendDeviceCommandToHolderAsync(IngestResourceId, deviceSourceId, commandName, payloadJson, cancellationToken);
            return;
        }

        await PublishSetAsync(deviceSourceId, payloadJson, cancellationToken);
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (!HoldsIngestLease && _ownership is { } ownership)
        {
            await ownership.SendDeviceCommandToHolderAsync(IngestResourceId, deviceSourceId, command, cancellationToken);
            return;
        }

        if (!_deviceRegistry.TryGetValue(deviceSourceId, out var discovered))
        {
            throw new KeyNotFoundException(
                $"No Zigbee2MQTT discovery record for '{deviceSourceId}'; the device's vendor keys are unknown, " +
                "so the canonical command cannot be translated to a /set payload.");
        }

        var wirePayload = Zigbee2MqttCommandTranslator.Translate(command, discovered);
        var payloadJson = JsonSerializer.Serialize(wirePayload, Zigbee2MqttJson.Default.IReadOnlyDictionaryStringObject);
        LogTypedCommandSent(logger, instanceId, deviceSourceId, command.DeviceType, payloadJson);

        await PublishSetAsync(deviceSourceId, payloadJson, cancellationToken);
    }

    public bool SupportsTypedCommands => true;

    private async Task PublishSetAsync(string deviceSourceId, string payloadJson, CancellationToken cancellationToken)
    {
        var connection = _connection;
        if (connection is null || !connection.IsConnected)
        {
            throw new MqttNotConnectedException("MQTT client is not connected.");
        }

        var sanitizedSourceId = ValidateMqttTopicName(deviceSourceId);

        await publishLock.WaitAsync(cancellationToken);
        try
        {
            var prefix = normalizedTopicPrefix;
            await connection.PublishAsync(
                new MqttOutboundMessage($"{prefix}/{sanitizedSourceId}/set", payloadJson, MqttReliability.AtLeastOnce,
                    ExpirySeconds: _commandExpirySeconds),
                cancellationToken);
        }
        finally
        {
            publishLock.Release();
        }
    }

    internal static string ValidateMqttTopicName(string topicName)
    {
        if (string.IsNullOrWhiteSpace(topicName))
        {
            throw new ArgumentException("MQTT topic name cannot be null or empty.", nameof(topicName));
        }

        var trimmed = topicName.Trim();
        if (trimmed.IndexOfAny(['+', '#', '\0']) >= 0 || trimmed.StartsWith('/') || trimmed.EndsWith('/')
            || trimmed.Contains("//", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The device id cannot be used in an MQTT topic: it holds a wildcard (+ or #), a NUL character or an empty topic level.",
                nameof(topicName));
        }

        return trimmed;
    }

    public PluginHealthReport GetHealth()
    {
        var now = DateTimeOffset.UtcNow;
        if (configurationError is not null)
        {
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, configurationError, now);
        }

        if (_leaseLoop is null)
        {
            return new PluginHealthReport(PluginHealthStatus.Unknown, bridgeHealthMessage ?? "Not started.", now);
        }

        if (!HoldsIngestLease)
        {
            return _standbyHealth
                ?? new PluginHealthReport(PluginHealthStatus.Unknown, "Waiting for the ingest lease.", now);
        }

        var connection = _connection;
        if (connection is not { IsConnected: true })
        {
            return new PluginHealthReport(PluginHealthStatus.Degraded, $"Connecting to MQTT broker {host}:{port}.", now);
        }

        if (bridgeHealthStatus is { } bridge)
        {
            return new PluginHealthReport(bridge, bridgeHealthMessage, bridgeHealthCheckedAt);
        }

        return new PluginHealthReport(PluginHealthStatus.Healthy, $"Connected to {host}:{port}.", now);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        await _startLock.WaitAsync();
        try
        {
            await StopIngestLeaseLoopAsync();
        }
        finally
        {
            _startLock.Release();
        }

        publishLock.Dispose();
        _startLock.Dispose();
    }

    private async Task ProcessMessageAsync(string topic, string payload, bool retained, CancellationToken cancellationToken)
    {
        await _ingestLock.WaitAsync(cancellationToken);
        try
        {
            await ProcessMessageCoreAsync(topic, payload, retained, cancellationToken);
        }
        finally
        {
            _ingestLock.Release();
        }
    }

    private async Task ProcessMessageCoreAsync(string topic, string payload, bool retained, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(topic))
        {
            return;
        }

        var topicSpan = topic.AsSpan().Trim('/');
        var prefix = normalizedTopicPrefix.AsSpan();
        if (!topicSpan.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || topicSpan.Length <= prefix.Length || topicSpan[prefix.Length] != '/')
        {
            return;
        }
        var remainder = topicSpan[(prefix.Length + 1)..];
        if (remainder.Equals("bridge/state", StringComparison.OrdinalIgnoreCase))
        {
            ProcessBridgeState(payload);
            return;
        }

        if (remainder.Equals("bridge/devices", StringComparison.OrdinalIgnoreCase))
        {
            await ProcessBridgeDevicesAsync(payload, cancellationToken);
            return;
        }

        if (remainder.Equals("bridge/event", StringComparison.OrdinalIgnoreCase))
        {
            await ProcessBridgeEventAsync(payload);
            return;
        }

        if (remainder.Equals("bridge/response/device/remove", StringComparison.OrdinalIgnoreCase))
        {
            await ProcessDeviceRemoveResponseAsync(payload, cancellationToken);
            return;
        }

        if (remainder.StartsWith("bridge/", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (remainder.EndsWith("/set", StringComparison.OrdinalIgnoreCase) || remainder.EndsWith("/get", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var names = _friendlyNames;
        var nameLookup = names.GetAlternateLookup<ReadOnlySpan<char>>();
        const string availabilitySuffix = "/availability";
        if (nameLookup.TryGetValue(remainder, out var friendlyName))
        {
            await ProcessDeviceStateAsync(friendlyName, payload, retained, cancellationToken);
            return;
        }
        if (remainder.EndsWith(availabilitySuffix, StringComparison.OrdinalIgnoreCase) &&
            nameLookup.TryGetValue(remainder[..^availabilitySuffix.Length], out friendlyName))
        {
            await host_services.DeviceEvents.DeviceAvailabilityChangedAsync(ResolveDeviceSourceId(friendlyName), ParseOnline(payload), cancellationToken);
            return;
        }

        if (remainder.EndsWith(availabilitySuffix, StringComparison.OrdinalIgnoreCase))
        {
            var unlistedName = remainder[..^availabilitySuffix.Length];
            if (!unlistedName.IsEmpty && !unlistedName.Contains('/') && !unlistedName.Trim().Equals("bridge", StringComparison.OrdinalIgnoreCase))
            {
                var name = unlistedName.Trim().ToString();
                await host_services.DeviceEvents.DeviceAvailabilityChangedAsync(ResolveDeviceSourceId(name), ParseOnline(payload), cancellationToken);
            }
        }
        else if (!remainder.IsEmpty && !remainder.Contains('/') && !remainder.Trim().Equals("bridge", StringComparison.OrdinalIgnoreCase))
        {
            await ProcessDeviceStateAsync(remainder.Trim().ToString(), payload, retained, cancellationToken);
        }
    }

    private async Task ProcessDeviceStateAsync(string friendlyName, string payload, bool retained, CancellationToken cancellationToken)
    {
        if (TryGetDiscoveredDevice(friendlyName, out var discovered))
        {
            if (discovered is DiscoveredSceneControllerDevice sceneController)
            {
                if (!retained)
                    await ProcessSceneControllerActionAsync(sceneController, payload, cancellationToken);
                return;
            }

            var canonical = Zigbee2MqttStateParser.Parse(
                discovered,
                id: Guid.Empty,
                sourceId: discovered.SourceId,
                friendlyName: friendlyName,
                rawPayload: payload,
                online: true,
                lastUpdateUtc: TryParseLastSeen(payload));

            if (canonical is not null)
            {
                await host_services.DeviceEvents.DeviceStateChangedAsync(discovered.SourceId, canonical, payload, cancellationToken);
                return;
            }
        }

        await host_services.DeviceEvents.DeviceStateChangedAsync(ResolveDeviceSourceId(friendlyName), payload, cancellationToken);
    }

    private async Task ProcessSceneControllerActionAsync(
        DiscoveredSceneControllerDevice discovered,
        string payload,
        CancellationToken cancellationToken)
    {
        string? actionValue = null;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("action", out var actionEl))
            {
                actionValue = actionEl.ValueKind == JsonValueKind.String ? actionEl.GetString() : null;
            }
        }
        catch (JsonException)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(actionValue))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var (eventType, eventPayload) = MapZ2MActionToEvent(actionValue);

        var @event = new Reeve.Contracts.DeviceEventOccurredEvent(
            DeviceId: Guid.Empty,
            EventType: eventType,
            Payload: eventPayload,
            OccurredAtUtc: now);

        await host_services.DeviceEvents.DeviceEventOccurredAsync(discovered.SourceId, @event, rawPayload: payload, observedAtUtc: TryParseLastSeen(payload), cancellationToken: cancellationToken);
    }

    public static (string EventType, Reeve.Contracts.DeviceEventPayload Payload) MapZ2MActionToEvent(string action)
    {
        var a = action.Trim();

        if (a.StartsWith("scene_", StringComparison.OrdinalIgnoreCase))
        {
            var sceneId = a["scene_".Length..];
            return (Reeve.Contracts.DeviceEventTypeTokens.SceneControllerScene,
                new Reeve.Contracts.DeviceEventPayload(SceneId: sceneId));
        }

        var parts = a.Split('_');
        if (parts.Length == 2 && int.TryParse(parts[0], out var buttonNum1Based))
        {
            var gesture = parts[1].ToLowerInvariant();
            var buttonIndex0Based = buttonNum1Based - 1;
            return gesture switch
            {
                "single" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonSingleClick,
                    new Reeve.Contracts.DeviceEventPayload(ButtonIndex: buttonIndex0Based)),
                "double" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonDoubleClick,
                    new Reeve.Contracts.DeviceEventPayload(ButtonIndex: buttonIndex0Based)),
                "triple" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonTripleClick,
                    new Reeve.Contracts.DeviceEventPayload(ButtonIndex: buttonIndex0Based)),
                "hold" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonHold,
                    new Reeve.Contracts.DeviceEventPayload(ButtonIndex: buttonIndex0Based)),
                "release" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonRelease,
                    new Reeve.Contracts.DeviceEventPayload(ButtonIndex: buttonIndex0Based)),
                _ => (Reeve.Contracts.DeviceEventTypeTokens.Raw,
                    new Reeve.Contracts.DeviceEventPayload(Raw: action))
            };
        }

        return a.ToLowerInvariant() switch
        {
            "single" or "on" or "1" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonSingleClick,
                new Reeve.Contracts.DeviceEventPayload(ButtonIndex: 0)),
            "double" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonDoubleClick,
                new Reeve.Contracts.DeviceEventPayload(ButtonIndex: 0)),
            "triple" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonTripleClick,
                new Reeve.Contracts.DeviceEventPayload(ButtonIndex: 0)),
            "hold" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonHold,
                new Reeve.Contracts.DeviceEventPayload(ButtonIndex: 0)),
            "release" => (Reeve.Contracts.DeviceEventTypeTokens.ButtonRelease,
                new Reeve.Contracts.DeviceEventPayload(ButtonIndex: 0)),
            _ => (Reeve.Contracts.DeviceEventTypeTokens.Raw,
                new Reeve.Contracts.DeviceEventPayload(Raw: action))
        };
    }

    private void ProcessBridgeState(string payload)
    {
        var (isOnline, state) = ParseBridgeState(payload);
        if (isOnline && state.Equals(OnlineState, StringComparison.OrdinalIgnoreCase))
            Interlocked.Exchange(ref _forceRediscovery, 1);
        bridgeHealthStatus = isOnline ? PluginHealthStatus.Healthy : PluginHealthStatus.Unhealthy;
        bridgeHealthMessage = isOnline ? $"Connected to {host}:{port}." : $"Bridge state reported '{state}'.";
        bridgeHealthCheckedAt = DateTimeOffset.UtcNow;
    }

    public static (bool IsOnline, string State) ParseBridgeState(string payload)
    {
        var raw = (payload ?? string.Empty).Trim();

        string state;
        try
        {
            using var document = JsonDocument.Parse(raw);
            state = document.RootElement.ValueKind switch
            {
                JsonValueKind.Object when document.RootElement.TryGetProperty(StateKey, out var stateEl)
                    && stateEl.ValueKind == JsonValueKind.String => stateEl.GetString() ?? raw,
                JsonValueKind.String => document.RootElement.GetString() ?? raw,
                _ => raw,
            };
        }
        catch (JsonException)
        {
            state = raw.Trim('"');
        }

        state = state.Trim();
        var isOnline = string.Equals(state, OnlineState, StringComparison.OrdinalIgnoreCase);
        return (isOnline, state);
    }

    private async Task ProcessBridgeDevicesAsync(string payload, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(payload);
        var devicesElement = document.RootElement.ValueKind switch
        {
            JsonValueKind.Array => document.RootElement,
            JsonValueKind.Object when document.RootElement.TryGetProperty("devices", out var nested) && nested.ValueKind == JsonValueKind.Array => nested,
            _ => default
        };

        if (devicesElement.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        if (devicesElement.GetArrayLength() > MaxDevicesPerSnapshot)
        {
            logger.LogWarning("[{InstanceId}] Ignoring bridge/devices snapshot that lists {Count} devices, over the limit of {Limit}.",
                instanceId, devicesElement.GetArrayLength(), MaxDevicesPerSnapshot);
            return;
        }

        Volatile.Write(ref _hasBridgeDevicesSnapshot, 1);

        if (Interlocked.Exchange(ref _forceRediscovery, 0) != 0) _discoveryFingerprints.Clear();

        var snapshotNames = new HashSet<string>(StringComparer.Ordinal);
        var presentIds = new HashSet<string>(StringComparer.Ordinal);
        var parsedDevices = new List<(JsonElement Element, TypedDiscoveredDevice Device)>();
        foreach (var element in devicesElement.EnumerateArray())
        {
            var routeName = TryReadString(element, FriendlyNameKey);
            if (routeName is not null)
            {
                snapshotNames.Add(routeName.Trim());
            }

            var discovered = TryParseTypedDiscoveredDevice(element);
            if (discovered is not null)
            {
                parsedDevices.Add((element, discovered));
                presentIds.Add(discovered.SourceId);
                _missingSince.Remove(discovered.SourceId);
            }
        }

        var now = _timeProvider.GetUtcNow();
        _friendlyNames = snapshotNames;
        await UpdateSlashSubscriptionsAsync(snapshotNames, cancellationToken);

        var knownNonCoordinators = _knownDevices.Where(pair => pair.Value is not DiscoveredCoordinatorDevice).ToArray();
        var missingNonCoordinators = knownNonCoordinators.Count(pair => !presentIds.Contains(pair.Key));
        var coordinatorOnly = devicesElement.GetArrayLength() == 1 &&
            TryParseTypedDiscoveredDevice(devicesElement[0]) is DiscoveredCoordinatorDevice && missingNonCoordinators >= 2;
        var massRemoval = knownNonCoordinators.Length >= 3 && missingNonCoordinators > knownNonCoordinators.Length / 2;
        var rejectRemoval = missingNonCoordinators > 0 && (coordinatorOnly || massRemoval);
        if (rejectRemoval)
        {
            if (!_massDeletionWarningLogged)
            {
                _massDeletionWarningLogged = true;
                logger.LogWarning("[{InstanceId}] Ignoring bridge/devices snapshot that would remove {MissingCount} of {KnownCount} known devices.", instanceId, missingNonCoordinators, knownNonCoordinators.Length);
            }
            var merged = new ConcurrentDictionary<string, TypedDiscoveredDevice>(
                Volatile.Read(ref _latestBridgeDevices), StringComparer.Ordinal);
            foreach (var (_, discovered) in parsedDevices)
            {
                if (merged.ContainsKey(discovered.SourceId) || merged.Count < MaxKnownDevices)
                    merged[discovered.SourceId] = discovered;
            }
            Volatile.Write(ref _latestBridgeDevices, merged);
        }
        else
        {
            _massDeletionWarningLogged = false;
            var latest = new ConcurrentDictionary<string, TypedDiscoveredDevice>(
                parsedDevices.Select(item => new KeyValuePair<string, TypedDiscoveredDevice>(item.Device.SourceId, item.Device)),
                StringComparer.Ordinal);
            Volatile.Write(ref _latestBridgeDevices, latest);
        }

        foreach (var (element, discovered) in parsedDevices)
        {
            if (!_knownDevices.ContainsKey(discovered.SourceId) && _knownDevices.Count >= MaxKnownDevices)
            {
                if (!_knownDeviceLimitLogged)
                {
                    _knownDeviceLimitLogged = true;
                    logger.LogWarning("[{InstanceId}] Not adding Zigbee2MQTT device {SourceId}: an instance tracks at most {Limit} devices.",
                        instanceId, discovered.SourceId, MaxKnownDevices);
                }
                continue;
            }
            var fingerprint = CreateDiscoveryFingerprint(element, discovered);
            if (_discoveryFingerprints.TryGetValue(discovered.SourceId, out var previous) && CryptographicOperations.FixedTimeEquals(previous, fingerprint))
            {
                _knownDevices[discovered.SourceId] = discovered;
                continue;
            }
            try
            {
                await host_services.DeviceEvents.DeviceDiscoveredAsync(discovered, cancellationToken);
                _discoveryFingerprints[discovered.SourceId] = fingerprint;
                RemoveFriendlyAliases(discovered.SourceId);
                RegisterDiscoveredDevice(discovered);
                _knownDevices[discovered.SourceId] = discovered;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "[{InstanceId}] Could not discover Zigbee2MQTT device {SourceId}; it will be retried.", instanceId, discovered.SourceId);
            }
        }

        if (rejectRemoval) return;

        foreach (var (id, known) in _knownDevices.ToArray())
        {
            if (presentIds.Contains(id)) continue;
            if (!_missingSince.TryGetValue(id, out var since)) _missingSince[id] = since = now;
            if (now - since >= _removalGracePeriod) await TryRemoveDeviceAsync(known, cancellationToken);
        }
    }

    private Task ProcessBridgeEventAsync(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var typeElement)) return Task.CompletedTask;
        var type = typeElement.ValueKind == JsonValueKind.String ? typeElement.GetString() : null;
        if (type is not ("device_leave" or "device_joined" or "device_announce")) return Task.CompletedTask;
        var data = root.TryGetProperty("data", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;
        var id = TryReadString(data, "ieee_address");
        var friendlyName = TryReadString(data, FriendlyNameKey);
        var known = id is not null && _knownDevices.TryGetValue(id, out var byId) ? byId
            : friendlyName is not null ? _knownDevices.Values.FirstOrDefault(d => d.FriendlyName == friendlyName) : null;
        if (known is not null)
        {
            if (type == "device_leave")
            {
                if (!_missingSince.ContainsKey(known.SourceId)) _missingSince[known.SourceId] = _timeProvider.GetUtcNow();
            }
            else
            {
                _missingSince.Remove(known.SourceId);
            }
        }
        return Task.CompletedTask;
    }

    private async Task ProcessDeviceRemoveResponseAsync(string payload, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || TryReadString(root, "status") != "ok" ||
            !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return;
        var id = TryReadString(data, "ieee_address") ?? TryReadString(data, "id");
        var name = TryReadString(data, FriendlyNameKey);
        var device = id is not null && _knownDevices.TryGetValue(id, out var byId) ? byId
            : _knownDevices.Values.FirstOrDefault(d => (id is not null && (d.FriendlyName == id || d.SourceTopic == id)) ||
                (name is not null && (d.FriendlyName == name || d.SourceTopic == name)));
        if (device is not null) await TryRemoveDeviceAsync(device, cancellationToken);
    }

    private async Task TryRemoveDeviceAsync(TypedDiscoveredDevice device, CancellationToken cancellationToken)
    {
        Volatile.Read(ref _latestBridgeDevices).TryRemove(device.SourceId, out _);
        try
        {
            await host_services.DeviceEvents.DeviceRemovedAsync(device.SourceId, cancellationToken);
            _knownDevices.Remove(device.SourceId);
            _missingSince.Remove(device.SourceId);
            _discoveryFingerprints.Remove(device.SourceId);
            RemoveFriendlyAliases(device.SourceId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _missingSince.TryAdd(device.SourceId, _timeProvider.GetUtcNow());
            logger.LogWarning(ex, "[{InstanceId}] Could not remove Zigbee2MQTT device {SourceId}; it will be retried.", instanceId, device.SourceId);
        }
    }

    private static byte[] CreateDiscoveryFingerprint(JsonElement element, TypedDiscoveredDevice device)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(device.SourceId);
        Append(device.FriendlyName);
        Append(TryReadString(element, "type") ?? string.Empty);
        if (element.TryGetProperty("definition", out var definition))
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(definition.GetRawText()));
        hash.AppendData([0]);
        Append(TryReadString(element, "software_build_id") ?? string.Empty);
        Append(TryReadString(element, "network_address") ?? string.Empty);
        return hash.GetHashAndReset();

        void Append(string value)
        {
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(value));
            hash.AppendData([0]);
        }
    }

    private void RemoveFriendlyAliases(string sourceId)
    {
        _deviceRegistry.TryRemove(sourceId, out _);
        foreach (var key in _deviceAliases.Where(pair => pair.Value.SourceId == sourceId).Select(pair => pair.Key).ToArray())
            _deviceAliases.TryRemove(key, out _);
    }

    private void RegisterDiscoveredDevice(TypedDiscoveredDevice discovered)
    {
        _deviceRegistry[discovered.SourceId] = discovered;
        foreach (var key in new[] { discovered.SourceTopic, discovered.FriendlyName })
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                _deviceAliases[key] = discovered;
            }
        }
    }

    private string ResolveDeviceSourceId(string friendlyName)
    {
        if (TryGetDiscoveredDevice(friendlyName, out var discovered))
            return discovered.SourceId;

        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("[Zigbee2Mqtt:{InstanceId}] Device {FriendlyName} has no discovery record; reporting with its friendly name.", instanceId, friendlyName);
        return friendlyName;
    }

    private bool TryGetDiscoveredDevice(string key, out TypedDiscoveredDevice discovered) =>
        _deviceRegistry.TryGetValue(key, out discovered!) || _deviceAliases.TryGetValue(key, out discovered!);

    private async Task UpdateSlashSubscriptionsAsync(HashSet<string> names, CancellationToken cancellationToken)
    {
        if (_connection is null) return;
        var connection = _connection;
        foreach (var removed in _slashSubscriptions.Where(name => !names.Contains(name)).ToArray())
        {
            await connection.UnsubscribeAsync($"{normalizedTopicPrefix}/{removed}", cancellationToken);
            await connection.UnsubscribeAsync($"{normalizedTopicPrefix}/{removed}/availability", cancellationToken);
            _slashSubscriptions.Remove(removed);
        }
        foreach (var added in names.Where(name => name.Contains('/') && !_slashSubscriptions.Contains(name)))
        {
            if (string.IsNullOrWhiteSpace(added) || added.IndexOfAny(['+', '#', '\0']) >= 0)
            {
                if (_invalidSlashNamesLogged.Count < MaxInvalidSlashNamesRemembered && _invalidSlashNamesLogged.Add(added))
                {
                    logger.LogWarning("[Zigbee2Mqtt:{InstanceId}] Skipping friendly name that cannot be used in MQTT filters.", instanceId);
                }
                continue;
            }

            if (added.Count(character => character == '/') == 1 &&
                added.EndsWith("/availability", StringComparison.OrdinalIgnoreCase))
            {
                _slashSubscriptions.Add(added);
                continue;
            }

            try
            {
                await connection.SubscribeAsync(new MqttSubscription($"{normalizedTopicPrefix}/{added}", MqttReliability.AtLeastOnce,
                    (inbound, ct) => ProcessMessageAsync(inbound.Topic, inbound.Payload, inbound.Retain, ct)), cancellationToken);
                await connection.SubscribeAsync(new MqttSubscription($"{normalizedTopicPrefix}/{added}/availability", MqttReliability.AtLeastOnce,
                    (inbound, ct) => ProcessMessageAsync(inbound.Topic, inbound.Payload, inbound.Retain, ct)), cancellationToken);
                _slashSubscriptions.Add(added);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "[Zigbee2Mqtt:{InstanceId}] Could not subscribe to friendly name {FriendlyName}; it will be retried.", instanceId, added);
            }
        }
    }

    private TypedDiscoveredDevice? TryParseTypedDiscoveredDevice(JsonElement element)
    {
        try
        {
            return ParseTypedDiscoveredDevice(element);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or JsonException)
        {
            logger.LogWarning("[{InstanceId}] Skipping a bridge/devices entry that could not be read: {Reason}", instanceId, ex.Message);
            return null;
        }
    }

    public static TypedDiscoveredDevice? ParseTypedDiscoveredDevice(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var type = TryReadString(element, "type");

        var sourceId = TryReadString(element, "ieee_address") ?? TryReadString(element, FriendlyNameKey);
        var sourceTopic = TryReadString(element, FriendlyNameKey) ?? sourceId;
        if (string.IsNullOrWhiteSpace(sourceId) || string.IsNullOrWhiteSpace(sourceTopic))
        {
            return null;
        }

        if (string.Equals(type, "Coordinator", StringComparison.OrdinalIgnoreCase))
        {
            var swBuildId = TryReadString(element, "software_build_id");
            var nwkAddr = TryReadString(element, "network_address");

            return new DiscoveredCoordinatorDevice(
                sourceId.Trim(),
                sourceTopic.Trim(),
                sourceTopic.Trim(),
                FirmwareVersion: swBuildId != null ? new DiscoveredTextFeature("software_build_id", "Firmware Version", false) : null,
                NetworkAddress: nwkAddr != null ? new DiscoveredTextFeature("network_address", "Network Address", false) : null);
        }

        var flatExposes = new List<FlatExpose>();
        if (element.TryGetProperty("definition", out var definition) &&
            definition.ValueKind == JsonValueKind.Object &&
            definition.TryGetProperty("exposes", out var exposes))
        {
            ParseFlatExposesRecursive(exposes, flatExposes);
        }

        var discovered = ClassifyAndMapDevice(sourceId.Trim(), sourceTopic.Trim(), sourceTopic.Trim(), flatExposes);

        return discovered;
    }

    private static void ParseFlatExposesRecursive(JsonElement element, List<FlatExpose> result)
    {
        if (result.Count >= MaxExposesPerDevice)
        {
            return;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                ParseFlatExposesRecursive(item, result);
            }
            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (element.TryGetProperty("features", out var features) && features.ValueKind == JsonValueKind.Array)
        {
            foreach (var feature in features.EnumerateArray())
            {
                ParseFlatExposesRecursive(feature, result);
            }
        }

        var property = TryReadString(element, "property") ?? TryReadString(element, "name");
        if (string.IsNullOrWhiteSpace(property))
        {
            return;
        }

        var type = TryReadString(element, "type");
        var label = TryReadString(element, "label") ?? BuildDisplayName(property);
        var access = TryReadInt32(element, "access") ?? 0;
        var unit = TryReadString(element, "unit");

        var endpoint = TryReadString(element, "endpoint");

        var min = TryReadFiniteDouble(element, "value_min");
        var max = TryReadFiniteDouble(element, "value_max");
        var step = TryReadFiniteDouble(element, "value_step");

        var values = ParseAllowedValues(element);

        result.Add(new FlatExpose
        {
            Type = type,
            Name = TryReadString(element, "name"),
            Property = property,
            Endpoint = endpoint,
            Label = label,
            Access = access,
            Unit = unit,
            Min = min,
            Max = max,
            Step = step,
            Values = values
        });
    }

    private static readonly HashSet<string> VacuumStateValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "cleaning", "clean", "docked", "charging", "returning", "return", "go_home", "paused", "standby",
    };

    public static TypedDiscoveredDevice ClassifyAndMapDevice(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        if (exposes.Any(e => e.Property == "brightness" || e.Property == "color_temp" || IsColorComposite(e)))
        {
            return MapLight(sourceId, friendlyName, sourceTopic, exposes);
        }

        if (exposes.Any(e => e.Property == LocalTemperatureKey)
            && exposes.Any(e => e.Property is OccupiedHeatingSetpointKey or "current_heating_setpoint"))
        {
            return MapClimate(sourceId, friendlyName, sourceTopic, exposes);
        }

        if (exposes.Any(e => e.Property == StateKey && e.Values != null &&
            e.Values.Any(v => VacuumStateValues.Contains(v))))
        {
            return MapVacuum(sourceId, friendlyName, sourceTopic, exposes);
        }

        if (exposes.Any(e => e.Property == StateKey && e.Values != null &&
            (e.Values.Contains("OPEN", StringComparer.OrdinalIgnoreCase) || e.Values.Contains("CLOSE", StringComparer.OrdinalIgnoreCase)) &&
            !e.Values.Contains("STOP", StringComparer.OrdinalIgnoreCase)))
        {
            return MapValve(sourceId, friendlyName, sourceTopic, exposes);
        }

        if (exposes.Any(e => e.Property == PositionKey) && !exposes.Any(e => e.Property == LocalTemperatureKey))
        {
            return MapCover(sourceId, friendlyName, sourceTopic, exposes);
        }

        if (exposes.Any(e => e.Property == "alarm")
            || exposes.Any(e => e.Property == WarningKey || e.Name == WarningKey))
        {
            return MapSiren(sourceId, friendlyName, sourceTopic, exposes);
        }

        if (exposes.Any(e => e.Property == "lock_state"))
        {
            return MapLock(sourceId, friendlyName, sourceTopic, exposes);
        }

        if (exposes.Any(e => e.Property == "fan_mode"))
        {
            return MapFan(sourceId, friendlyName, sourceTopic, exposes);
        }

        if (exposes.Any(e => e.Property == TemperatureKey && e.IsControllable)
            && exposes.Any(e => e.Property == StateKey || e.Name == StateKey)
            && exposes.Any(e => e.Property == "away_mode" || e.Property == "operation_mode"
                                || (e.Property == "mode" && e.IsControllable))
            && !(exposes.Any(e => e.Property == LocalTemperatureKey)
                 && exposes.Any(e => e.Property == OccupiedHeatingSetpointKey || e.Property == "current_heating_setpoint"))
            && !exposes.Any(e => e.Property == HumidityKey || e.Property == TargetHumidityKey))
        {
            return MapWaterHeater(sourceId, friendlyName, sourceTopic, exposes);
        }

        if (exposes.Any(e => (e.Property == TargetHumidityKey || e.Property == HumidityKey) && e.IsControllable)
            && exposes.Any(e => e.Property == StateKey || e.Name == StateKey)
            && !exposes.Any(e => e.Property == LocalTemperatureKey))
        {
            return MapHumidifier(sourceId, friendlyName, sourceTopic, exposes);
        }

        if (exposes.Any(e => e.Property is "media_state" or "media_player" or "playback"))
        {
            return MapMediaPlayer(sourceId, friendlyName, sourceTopic, exposes);
        }

        if (exposes.Any(e => e.Property == "smoke" || e.Property == "carbon_monoxide"))
        {
            return MapSmokeCoDetector(sourceId, friendlyName, sourceTopic, exposes);
        }

        if (exposes.Any(e => e.Property == "gas"))
        {
            return MapGasDetector(sourceId, friendlyName, sourceTopic, exposes);
        }

        if (exposes.Any(e => e.Property == StateKey || e.Name == StateKey) &&
            exposes.Any(e => e.Property == PowerKey || e.Property == VoltageKey || e.Property == CurrentKey || e.Property == EnergyKey))
        {
            return MapOutlet(sourceId, friendlyName, sourceTopic, exposes);
        }

        if (exposes.Any(IsGangExpose))
        {
            return MapSwitch(sourceId, friendlyName, sourceTopic, exposes);
        }

        if (exposes.Any(e => e.Property is TemperatureKey or HumidityKey or "illuminance" or "occupancy"
                or "contact" or "co2" or "voc" or "pm25" or "pm10" or "pm1" or "formaldehyd"
                or "formaldehyde" or "soil_moisture" or "noise" or PowerKey or EnergyKey or VoltageKey
                or CurrentKey or "presence" or "motion" or "water_leak" or "vibration" or "tamper"))
        {
            return MapSensor(sourceId, friendlyName, sourceTopic, exposes);
        }

        if (exposes.Any(e => e.Property == ArmModeKey || e.Name == ArmModeKey))
        {
            return MapAlarmControlPanel(sourceId, friendlyName, sourceTopic, exposes);
        }

        if (exposes.Any(e => e.Property == "action"))
        {
            return MapSceneController(sourceId, friendlyName, sourceTopic, exposes);
        }

        return new DiscoveredUnknownDevice(sourceId, friendlyName, sourceTopic, MapUnmapped(exposes));
    }

    private static DiscoveredLightDevice MapLight(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var state = ConsumeToggle(exposes, StateKey, StateLabel) ?? new DiscoveredToggleFeature(StateKey, StateLabel, true);
        var brightness = ConsumeBrightnessNumeric(exposes);
        var colorTemp = ConsumeColorTempNumeric(exposes);
        var effect = ConsumeEffect(exposes);

        var color = ConsumeColor(exposes);

        var transition = ConsumeNumeric(exposes, "transition", "Transition");

        DiscoveredEnumFeature? colorMode = null;
        var colorModeExpose = exposes.FirstOrDefault(e => e.Property == "color_mode" && !e.Consumed);
        if (colorModeExpose != null)
        {
            colorModeExpose.Consumed = true;
            var modes = colorModeExpose.Values?.ToArray() ?? [];
            colorMode = new DiscoveredEnumFeature(
                colorModeExpose.Property!, colorModeExpose.Label ?? "Color Mode",
                colorModeExpose.IsControllable, modes);
        }

        return new DiscoveredLightDevice(sourceId, friendlyName, sourceTopic, state, brightness, colorTemp, color, effect,
            UnmappedProperties: MapUnmapped(exposes), Transition: transition, ColorMode: colorMode);
    }

    private static DiscoveredClimateDevice MapClimate(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var currentTemp = ConsumeNumeric(exposes, LocalTemperatureKey, "Current Temperature");
        var targetTemp = ConsumeNumeric(exposes, OccupiedHeatingSetpointKey, "Target Temperature")
                         ?? ConsumeNumeric(exposes, "current_heating_setpoint", "Target Temperature");
        var mode = ConsumeEnum(exposes, "system_mode", "System Mode", Zigbee2MqttCanonicalMaps.ClimateMode);
        var runningState = ConsumeEnum(exposes, "running_state", "Running State", Zigbee2MqttCanonicalMaps.ClimateRunningState);
        var localTempCalibration = ConsumeNumeric(exposes, "local_temperature_calibration", "Local Temperature Calibration");
        var preset = ConsumeEnum(exposes, "preset", "Preset", Zigbee2MqttCanonicalMaps.ClimatePreset);
        var position = ConsumeNumeric(exposes, PositionKey, "Position");
        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);
        var workdaysSchedule = ConsumeText(exposes, "workdays_schedule", "Workdays Schedule");
        var holidaysSchedule = ConsumeText(exposes, "holidays_schedule", "Holidays Schedule");
        var childLock = ConsumeEnum(exposes, "child_lock", "Child Lock", Zigbee2MqttCanonicalMaps.ChildLock);
        var awayMode = ConsumeEnum(exposes, "away_mode", "Away Mode", Zigbee2MqttCanonicalMaps.EnabledDisabled);
        var autoLock = ConsumeEnum(exposes, "auto_lock", "Auto Lock", Zigbee2MqttCanonicalMaps.EnabledDisabled);
        var windowDetection = ConsumeEnum(exposes, "window_detection", "Window Detection", Zigbee2MqttCanonicalMaps.EnabledDisabled);
        var ecoTemperature = ConsumeNumeric(exposes, "eco_temperature", "Eco Temperature");
        var comfortTemperature = ConsumeNumeric(exposes, "comfort_temperature", "Comfort Temperature");
        var awayPresetTemperature = ConsumeNumeric(exposes, "away_preset_temperature", "Away Preset Temperature");
        var boostTime = ConsumeNumeric(exposes, "boost_time", "Boost Time");
        var awayPresetDays = ConsumeNumeric(exposes, "away_preset_days", "Away Preset Days");
        var week = ConsumeEnum(exposes, "week", "Week", Zigbee2MqttCanonicalMaps.ScheduleWeek);

        DiscoveredNumericFeature? heatingSetpoint = null;
        DiscoveredNumericFeature? coolingSetpoint = null;
        if (PeekExpose(exposes, "occupied_cooling_setpoint") is { } coolingExpose)
        {
            coolingExpose.Consumed = true;
            coolingSetpoint = NumericFeatureOf(coolingExpose, "Cooling Setpoint");
            if (PeekExpose(exposes, OccupiedHeatingSetpointKey) is { } heatingExpose)
            {
                heatingSetpoint = NumericFeatureOf(heatingExpose, "Heating Setpoint");
            }
        }

        var currentHumidity = ConsumeNumeric(exposes, "current_humidity", "Current Humidity")
                              ?? ConsumeNumeric(exposes, HumidityKey, "Current Humidity");
        var targetHumidity = ConsumeNumeric(exposes, TargetHumidityKey, "Target Humidity");
        var climateFanMode = ConsumeEnum(exposes, "fan_mode", "Fan Mode", Zigbee2MqttCanonicalMaps.ClimateFanMode);
        var swingMode = ConsumeEnum(exposes, "swing_mode", "Swing Mode", Zigbee2MqttCanonicalMaps.ClimateSwingMode);
        var swingHorizontalMode = ConsumeEnum(exposes, "swing_horizontal", "Swing Horizontal Mode", Zigbee2MqttCanonicalMaps.ClimateSwingMode)
                                  ?? ConsumeEnum(exposes, "swing_horizontal_mode", "Swing Horizontal Mode", Zigbee2MqttCanonicalMaps.ClimateSwingMode);

        return new DiscoveredClimateDevice(sourceId, friendlyName, sourceTopic,
            currentTemp, targetTemp, mode, runningState, localTempCalibration,
            preset, position, batteryLow, workdaysSchedule, holidaysSchedule,
            childLock, awayMode, autoLock, windowDetection,
            ecoTemperature, comfortTemperature, awayPresetTemperature,
            boostTime, awayPresetDays, week,
            MapUnmapped(exposes),
            heatingSetpoint, coolingSetpoint,
            currentHumidity, targetHumidity,
            climateFanMode, swingMode, swingHorizontalMode);
    }

    private static DiscoveredOutletDevice MapOutlet(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var channels = ConsumeChannels(exposes);
        var power = ConsumeNumeric(exposes, PowerKey, "Power");
        var voltage = ConsumeNumeric(exposes, VoltageKey, "Voltage");
        var current = ConsumeNumeric(exposes, CurrentKey, "Current");
        var energy = ConsumeNumeric(exposes, EnergyKey, "Energy");

        var backlight = ConsumeToggle(exposes, "backlight_mode", "Backlight");
        var powerOnBehavior = ConsumePowerOnBehavior(exposes);
        var childLock = ConsumeEnum(exposes, "child_lock", "Child Lock", Zigbee2MqttCanonicalMaps.ChildLock);
        var indicatorMode = ConsumeOpenEnum(exposes, "indicator_mode", "Indicator Mode");

        return new DiscoveredOutletDevice(sourceId, friendlyName, sourceTopic, channels, power, voltage, current, energy,
            MapUnmapped(exposes), backlight, powerOnBehavior, childLock, indicatorMode);
    }

    private static DiscoveredSwitchDevice MapSwitch(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var channels = ConsumeChannels(exposes);
        var backlight = ConsumeToggle(exposes, "backlight_mode", "Backlight");
        var powerOnBehavior = ConsumePowerOnBehavior(exposes);
        var childLock = ConsumeEnum(exposes, "child_lock", "Child Lock", Zigbee2MqttCanonicalMaps.ChildLock);
        var indicatorMode = ConsumeOpenEnum(exposes, "indicator_mode", "Indicator Mode");

        return new DiscoveredSwitchDevice(sourceId, friendlyName, sourceTopic, channels, backlight, powerOnBehavior,
            MapUnmapped(exposes), childLock, indicatorMode);
    }

    private static DiscoveredEnumFeature? ConsumePowerOnBehavior(List<FlatExpose> exposes) =>
        ConsumeEnum(exposes, "power_on_behavior", "Power On Behavior", Zigbee2MqttCanonicalMaps.PowerOnBehavior)
        ?? ConsumeEnum(exposes, "power_outage_memory", "Power On Behavior", Zigbee2MqttCanonicalMaps.PowerOnBehavior);

    private static DiscoveredSensorDevice MapSensor(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var temp = ConsumeNumeric(exposes, TemperatureKey, "Temperature");
        var humidity = ConsumeNumeric(exposes, HumidityKey, "Humidity");
        var illuminance = ConsumeNumeric(exposes, "illuminance", "Illuminance")
                          ?? ConsumeNumeric(exposes, "illuminance_lux", "Illuminance");
        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);
        var batteryLevel = ConsumeBatteryLevel(exposes);
        var contactExpose = exposes.FirstOrDefault(e => e.Property == "contact" && !e.Consumed);
        if (contactExpose != null) contactExpose.Consumed = true;
        var contactOpen = contactExpose is null
            ? null
            : new DiscoveredToggleFeature("contact", contactExpose.Label ?? "Contact", false);

        var co2 = ConsumeNumeric(exposes, "co2", "CO₂");
        var voc = ConsumeNumeric(exposes, "voc", "VOC");
        var pm1 = ConsumeNumeric(exposes, "pm1", "PM1");
        var pm25 = ConsumeNumeric(exposes, "pm25", "PM2.5");
        var pm10 = ConsumeNumeric(exposes, "pm10", "PM10");
        var formaldehyde = ConsumeNumeric(exposes, "formaldehyd", "Formaldehyde")
                           ?? ConsumeNumeric(exposes, "formaldehyde", "Formaldehyde");
        var airQualityIndex = ConsumeNumeric(exposes, "aqi", "Air Quality Index")
                              ?? ConsumeNumeric(exposes, "air_quality_index", "Air Quality Index");
        var soilMoisture = ConsumeNumeric(exposes, "soil_moisture", "Soil Moisture");
        var noise = ConsumeNumeric(exposes, "noise", "Noise");
        var uvIndex = ConsumeNumeric(exposes, "uv", "UV Index")
                      ?? ConsumeNumeric(exposes, "uv_index", "UV Index");

        var power = ConsumeNumeric(exposes, PowerKey, "Power");
        var energy = ConsumeNumeric(exposes, EnergyKey, "Energy");
        var voltage = ConsumeNumeric(exposes, VoltageKey, "Voltage");
        var current = ConsumeNumeric(exposes, CurrentKey, "Current");

        var occupancyDetected = ConsumeToggle(exposes, "occupancy", "Occupancy Detected");
        var presenceDetected = ConsumeToggle(exposes, "presence", "Presence Detected");
        var motionDetected = ConsumeToggle(exposes, "motion", "Motion Detected");
        var leakDetected = ConsumeToggle(exposes, "water_leak", "Leak Detected");
        var vibrationDetected = ConsumeToggle(exposes, "vibration", "Vibration Detected");
        var tamperDetected = ConsumeToggle(exposes, "tamper", "Tamper Detected");

        return new DiscoveredSensorDevice(sourceId, friendlyName, sourceTopic, temp, humidity, illuminance,
            MotionDetected: motionDetected,
            BatteryLow: batteryLow,
            BatteryLevel: batteryLevel,
            UnmappedProperties: MapUnmapped(exposes),
            ContactOpen: contactOpen,
            Co2: co2,
            Voc: voc,
            Pm1: pm1,
            Pm25: pm25,
            Pm10: pm10,
            Formaldehyde: formaldehyde,
            AirQualityIndex: airQualityIndex,
            SoilMoisture: soilMoisture,
            Noise: noise,
            UvIndex: uvIndex,
            Power: power,
            Energy: energy,
            Voltage: voltage,
            Current: current,
            OccupancyDetected: occupancyDetected,
            PresenceDetected: presenceDetected,
            LeakDetected: leakDetected,
            VibrationDetected: vibrationDetected,
            TamperDetected: tamperDetected);
    }

    private static DiscoveredValveDevice MapValve(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var stateExpose = exposes.FirstOrDefault(e => e.Property == StateKey && !e.Consumed);
        if (stateExpose != null) stateExpose.Consumed = true;
        var isOpen = stateExpose is null
            ? new DiscoveredToggleFeature(StateKey, StateLabel, true)
            : new DiscoveredToggleFeature(stateExpose.Property!, stateExpose.Label ?? StateLabel, stateExpose.IsControllable);

        var stateEnum = ConsumeEnum(exposes, "valve_state", "Valve State", Zigbee2MqttCanonicalMaps.ValveState);

        var position = ConsumeNumeric(exposes, PositionKey, "Position");

        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);

        return new DiscoveredValveDevice(sourceId, friendlyName, sourceTopic, isOpen, stateEnum, position, batteryLow, MapUnmapped(exposes));
    }

    private static DiscoveredVacuumDevice MapVacuum(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var stateProperty = exposes.FirstOrDefault(e => e.Property == StateKey && !e.Consumed)?.Property ?? StateKey;

        var activity = ConsumeEnum(exposes, StateKey, "Activity", Zigbee2MqttCanonicalMaps.VacuumActivity);

        var command = new DiscoveredEnumFeature(stateProperty, "Command", IsControllable: true, VacuumCommandTokens.All);

        var fanSpeed = ConsumeOpenEnum(exposes, "fan_speed", "Fan Speed")
                       ?? ConsumeOpenEnum(exposes, "suction", "Fan Speed")
                       ?? ConsumeOpenEnum(exposes, "mode", "Fan Speed");

        var batteryLevel = ConsumeBatteryLevel(exposes);

        return new DiscoveredVacuumDevice(sourceId, friendlyName, sourceTopic, activity, command, fanSpeed, batteryLevel,
            MapUnmapped(exposes));
    }

    private static DiscoveredCoverDevice MapCover(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var position = ConsumeNumeric(exposes, PositionKey, "Position")!;
        var stateControl = ConsumeEnum(exposes, StateKey, StateLabel, Zigbee2MqttCanonicalMaps.CoverState);
        var moving = ConsumeToggle(exposes, "moving", "Moving");
        var tiltAngle = ConsumeNumeric(exposes, "tilt_angle", "Tilt Angle");
        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);
        var tiltPercent = ConsumeNumeric(exposes, "tilt", "Tilt Percent");
        DiscoveredEnumFeature? deviceClass = null;

        return new DiscoveredCoverDevice(sourceId, friendlyName, sourceTopic, position, stateControl, moving, tiltAngle, batteryLow, MapUnmapped(exposes),
            TiltPercent: tiltPercent, DeviceClass: deviceClass);
    }

    private static DiscoveredLockDevice MapLock(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var lockState = ConsumeEnum(exposes, "lock_state", "Lock State", Zigbee2MqttCanonicalMaps.LockState)!;
        var batteryLevel = ConsumeBatteryLevel(exposes);
        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);
        var doorState = ConsumeEnum(exposes, "door_state", "Door State", Zigbee2MqttCanonicalMaps.DoorState);
        var changedBy = ConsumeText(exposes, "action_user", "Changed By")
                        ?? ConsumeText(exposes, "action_source_name", "Changed By");

        return new DiscoveredLockDevice(sourceId, friendlyName, sourceTopic, lockState, batteryLevel, batteryLow, MapUnmapped(exposes),
            doorState, changedBy);
    }

    private static DiscoveredFanDevice MapFan(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var state = ConsumeToggle(exposes, StateKey, "Fan State") ?? new DiscoveredToggleFeature(StateKey, "Fan State", true);
        var fanMode = ConsumeEnum(exposes, "fan_mode", "Fan Mode", Zigbee2MqttCanonicalMaps.FanMode)!;
        var oscillation = ConsumeToggle(exposes, "oscillation", "Oscillation");
        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);
        var direction = ConsumeEnum(exposes, "fan_direction", "Direction", Zigbee2MqttCanonicalMaps.FanDirection);

        return new DiscoveredFanDevice(sourceId, friendlyName, sourceTopic, state, fanMode, oscillation, batteryLow, MapUnmapped(exposes),
            Direction: direction);
    }

    private static DiscoveredSmokeCoDetectorDevice MapSmokeCoDetector(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var smoke = ConsumeToggle(exposes, "smoke", "Smoke Detected");
        var carbonMonoxide = ConsumeToggle(exposes, "carbon_monoxide", "CO Detected");
        var coPpm = ConsumeNumeric(exposes, "co", "CO PPM")
                    ?? ConsumeNumeric(exposes, "carbon_monoxide_ppm", "CO PPM");
        var testMode = ConsumeToggle(exposes, "test", "Test Mode");
        var batteryLevel = ConsumeBatteryLevel(exposes);
        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);

        return new DiscoveredSmokeCoDetectorDevice(sourceId, friendlyName, sourceTopic, smoke, carbonMonoxide, coPpm, testMode, batteryLevel, batteryLow, MapUnmapped(exposes));
    }

    private static DiscoveredGasDetectorDevice MapGasDetector(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var gas = ConsumeToggle(exposes, "gas", "Gas Detected");
        var gasConcentration = ConsumeNumeric(exposes, "gas_density", "Gas Concentration")
                               ?? ConsumeNumeric(exposes, "gas_value", "Gas Concentration");
        var testMode = ConsumeToggle(exposes, "test", "Test Mode");
        var batteryLevel = ConsumeBatteryLevel(exposes);
        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);

        return new DiscoveredGasDetectorDevice(sourceId, friendlyName, sourceTopic, gas, gasConcentration, testMode, batteryLevel, batteryLow, MapUnmapped(exposes));
    }

    private static DiscoveredSirenDevice MapSiren(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var warning = exposes.FirstOrDefault(e => !e.Consumed && (e.Property == WarningKey || e.Name == WarningKey));
        if (warning != null)
        {
            return MapWarningSiren(sourceId, friendlyName, sourceTopic, exposes, warning);
        }

        var alarm = ConsumeToggle(exposes, "alarm", "Alarm") ?? new DiscoveredToggleFeature("alarm", "Alarm", true);
        var tone = ConsumeSirenTone(exposes);
        var volume = ConsumeNumeric(exposes, "volume", "Volume");
        var duration = ConsumeNumeric(exposes, "duration", "Duration");

        return new DiscoveredSirenDevice(sourceId, friendlyName, sourceTopic, alarm, tone, volume, duration, MapUnmapped(exposes));
    }

    internal const string WarningModeStop = "stop";

    internal static readonly string[] WarningLevelValues = ["low", "medium", "high", "very_high"];

    private static readonly int[] WarningLevelPercents = [25, 50, 75, 100];

    internal static int? WarningLevelToPercent(string? level)
    {
        if (level == null) return null;
        for (var i = 0; i < WarningLevelValues.Length; i++)
        {
            if (string.Equals(level, WarningLevelValues[i], StringComparison.OrdinalIgnoreCase))
            {
                return WarningLevelPercents[i];
            }
        }
        return null;
    }

    internal static string PercentToWarningLevel(double percent)
    {
        var clamped = Math.Clamp(percent, 0, 100);
        var bestIndex = 0;
        var bestDistance = double.MaxValue;
        for (var i = 0; i < WarningLevelPercents.Length; i++)
        {
            var distance = Math.Abs(clamped - WarningLevelPercents[i]);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                bestIndex = i;
            }
        }
        return WarningLevelValues[bestIndex];
    }

    private static DiscoveredSirenDevice MapWarningSiren(
        string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes, FlatExpose warning)
    {
        var wrapperKey = warning.Property ?? warning.Name ?? WarningKey;
        warning.Consumed = true;
        var controllable = warning.IsControllable || warning.Access == 0;

        var modeExpose = exposes.FirstOrDefault(e => !e.Consumed && e.Property == "mode");
        DiscoveredEnumFeature? tone = null;
        if (modeExpose != null)
        {
            modeExpose.Consumed = true;
            var modes = (modeExpose.Values ?? [])
                .Where(v => !string.Equals(v, WarningModeStop, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            tone = new DiscoveredEnumFeature("mode", modeExpose.Label ?? "Tone", modeExpose.IsControllable, modes);
        }

        var levelExpose = exposes.FirstOrDefault(e => !e.Consumed && (e.Property == "level" || e.Property == "strobe_level"));
        DiscoveredNumericFeature? volume = null;
        if (levelExpose != null)
        {
            levelExpose.Consumed = true;
            volume = new DiscoveredNumericFeature(levelExpose.Property!, levelExpose.Label ?? "Volume",
                levelExpose.IsControllable, MinValue: 0, MaxValue: 100, Unit: "percent");
        }

        var strobe = ConsumeToggle(exposes, "strobe", "Strobe");

        var duration = ConsumeNumeric(exposes, "duration", "Duration");

        var isOn = new DiscoveredToggleFeature("mode", "Alarm", controllable);

        return new DiscoveredSirenDevice(sourceId, friendlyName, sourceTopic, isOn, tone, volume, duration,
            MapUnmapped(exposes), Strobe: strobe, WarningComposite: true, WarningWrapperKey: wrapperKey);
    }

    private static DiscoveredEnumFeature? ConsumeSirenTone(List<FlatExpose> exposes)
    {
        var e = exposes.FirstOrDefault(e => e.Property == "melody" && !e.Consumed);
        if (e == null || e.Values == null || e.Values.Count == 0) return null;
        e.Consumed = true;
        return new DiscoveredEnumFeature(e.Property!, e.Label ?? "Tone", e.IsControllable, e.Values.ToArray());
    }

    private static DiscoveredHumidifierDevice MapHumidifier(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var isOn = ConsumeToggle(exposes, StateKey, StateLabel) ?? new DiscoveredToggleFeature(StateKey, StateLabel, true);
        var currentHumidity = ConsumeNumeric(exposes, HumidityKey, "Current Humidity");
        var targetHumidity = ConsumeNumeric(exposes, TargetHumidityKey, "Target Humidity");
        var mode = ConsumeOpenEnum(exposes, "mode", "Mode");
        var deviceClass = ConsumeEnum(exposes, "device_class", "Device Class", Zigbee2MqttCanonicalMaps.HumidifierDeviceClass);
        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);

        return new DiscoveredHumidifierDevice(sourceId, friendlyName, sourceTopic, isOn,
            currentHumidity, targetHumidity, mode, deviceClass, batteryLow, MapUnmapped(exposes));
    }

    private static DiscoveredWaterHeaterDevice MapWaterHeater(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var isOn = ConsumeToggle(exposes, StateKey, StateLabel) ?? new DiscoveredToggleFeature(StateKey, StateLabel, true);
        var currentTemperature = ConsumeNumeric(exposes, "current_temperature", "Current Temperature")
                                 ?? ConsumeNumeric(exposes, LocalTemperatureKey, "Current Temperature");
        var targetTemperature = ConsumeNumeric(exposes, TemperatureKey, "Target Temperature");
        var mode = ConsumeOpenEnum(exposes, "operation_mode", "Mode")
                   ?? ConsumeOpenEnum(exposes, "mode", "Mode");
        var awayMode = ConsumeToggle(exposes, "away_mode", "Away Mode");

        return new DiscoveredWaterHeaterDevice(sourceId, friendlyName, sourceTopic, isOn,
            currentTemperature, targetTemperature, mode, awayMode, MapUnmapped(exposes));
    }

    private static DiscoveredMediaPlayerDevice MapMediaPlayer(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var state = ConsumeEnum(exposes, "media_state", StateLabel, Zigbee2MqttCanonicalMaps.MediaPlayerState);
        var volume = ConsumeNumeric(exposes, "volume", "Volume");
        var muted = ConsumeToggle(exposes, "muted", "Muted");
        var source = ConsumeOpenEnum(exposes, "source", "Source");
        var soundMode = ConsumeOpenEnum(exposes, "sound_mode", "Sound Mode");
        var mediaTitle = ConsumeText(exposes, "media_title", "Media Title");
        var mediaArtist = ConsumeText(exposes, "media_artist", "Media Artist");
        var command = ConsumeEnum(exposes, "playback", "Command", Zigbee2MqttCanonicalMaps.MediaPlayerCommand);

        return new DiscoveredMediaPlayerDevice(sourceId, friendlyName, sourceTopic,
            state, volume, muted, source, soundMode, mediaTitle, mediaArtist, command, MapUnmapped(exposes));
    }

    private static DiscoveredAlarmControlPanelDevice MapAlarmControlPanel(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var state = ConsumeEnum(exposes, ArmModeKey, "Arm Mode", Zigbee2MqttCanonicalMaps.AlarmControlPanelState)
                    ?? new DiscoveredEnumFeature(ArmModeKey, "Arm Mode", IsControllable: true,
                        AllowedValues: AlarmControlPanelStateTokens.All);
        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);

        return new DiscoveredAlarmControlPanelDevice(sourceId, friendlyName, sourceTopic, state, batteryLow, MapUnmapped(exposes));
    }

    private static DiscoveredEnumFeature? ConsumeOpenEnum(List<FlatExpose> exposes, string property, string defaultLabel)
    {
        var e = exposes.FirstOrDefault(e => e.Property == property && !e.Consumed);
        if (e == null) return null;
        e.Consumed = true;
        var values = e.Values?.ToArray() ?? [];
        return new DiscoveredEnumFeature(e.Property!, e.Label ?? defaultLabel, e.IsControllable, values);
    }

    private static readonly string[] PositionalEndpointOrder =
    [
        "top_left", "top", "top_right",
        "left", "center_left", "center", "center_right", "right",
        "bottom_left", "bottom", "bottom_right",
        "up", "down",
    ];

    private static bool IsGangExpose(FlatExpose e) =>
        e.Property != null &&
        e.Name == StateKey &&
        (e.Property == StateKey ||
         (GangEndpoint(e) is { Length: > 0 } ep && string.Equals(e.Property, $"state_{ep}", StringComparison.Ordinal)));

    private static string? GangEndpoint(FlatExpose e) =>
        e.Endpoint ??
        (e.Property is { } p && p.StartsWith(StatePrefix, StringComparison.Ordinal) ? p[StatePrefix.Length..] : null);

    private static bool IsStateGangProperty(string property) =>
        property == StateKey || property.StartsWith("state_l", StringComparison.Ordinal);

    private static (int Family, string Group, int Ordinal) GangOrderKey(string? endpoint)
    {
        if (string.IsNullOrEmpty(endpoint))
        {
            return (0, string.Empty, 0);
        }

        var digits = 0;
        while (digits < endpoint.Length && char.IsAsciiDigit(endpoint[^(digits + 1)]))
        {
            digits++;
        }

        if (digits > 0 &&
            int.TryParse(endpoint[^digits..], NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal))
        {
            return (1, endpoint[..^digits], ordinal);
        }

        var rank = Array.IndexOf(PositionalEndpointOrder, endpoint);
        return rank >= 0 ? (2, string.Empty, rank) : (3, endpoint, 0);
    }

    private static List<DiscoveredSwitchChannel> ConsumeChannels(List<FlatExpose> exposes)
    {
        var gangs = exposes.Where(IsGangExpose).ToList();

        var ordered = gangs.Where(e => IsStateGangProperty(e.Property!))
                           .OrderBy(e => e.Property!, StringComparer.Ordinal)
                           .Concat(gangs.Where(e => !IsStateGangProperty(e.Property!))
                                        .Select(e => (Expose: e, Key: GangOrderKey(GangEndpoint(e))))
                                        .OrderBy(g => g.Key.Family)
                                        .ThenBy(g => g.Key.Group, StringComparer.Ordinal)
                                        .ThenBy(g => g.Key.Ordinal)
                                        .ThenBy(g => g.Expose.Property!, StringComparer.Ordinal)
                                        .Select(g => g.Expose))
                           .ToList();

        var ambiguous = ordered.GroupBy(e => e.Label ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                               .Where(g => g.Count() > 1)
                               .Select(g => g.Key)
                               .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var channels = new List<DiscoveredSwitchChannel>();
        var index = 1;

        foreach (var e in ordered)
        {
            e.Consumed = true;

            var name = e.Label;
            if (string.IsNullOrWhiteSpace(name))
            {
                name = BuildDisplayName(e.Property!);
            }
            else if (ordered.Count > 1 && ambiguous.Contains(name))
            {
                name = $"{name} {index}";
            }

            var key = e.Property!;
            var sourceId = key.StartsWith(StatePrefix, StringComparison.Ordinal) ? key[StatePrefix.Length..] : key;
            channels.Add(new DiscoveredSwitchChannel(index++, name, key, e.IsControllable) { SourceId = sourceId });
        }

        return channels;
    }

    private static DiscoveredToggleFeature? ConsumeToggle(List<FlatExpose> exposes, string property, string defaultLabel)
    {
        var e = exposes.FirstOrDefault(e => e.Property == property && !e.Consumed);
        if (e == null) return null;
        e.Consumed = true;
        return new DiscoveredToggleFeature(e.Property!, e.Label ?? defaultLabel, e.IsControllable);
    }

    private static DiscoveredNumericFeature? ConsumeNumeric(List<FlatExpose> exposes, string property, string defaultLabel)
    {
        var e = exposes.FirstOrDefault(e => e.Property == property && !e.Consumed);
        if (e == null) return null;
        e.Consumed = true;
        return NumericFeatureOf(e, defaultLabel);
    }

    private static DiscoveredNumericFeature? ConsumeBatteryLevel(List<FlatExpose> exposes)
    {
        if (ConsumeNumeric(exposes, "battery", "Battery Level") is { } measured) return measured;

        var e = exposes.FirstOrDefault(e => e.Property == "battery_state" && !e.Consumed);
        if (e == null) return null;
        if (e.Values != null && !e.Values.Any(Zigbee2MqttCanonicalMaps.BatteryStatePercent.ContainsKey)) return null;

        e.Consumed = true;
        return new DiscoveredNumericFeature(
            e.Property!, "Battery Level", IsControllable: false, MinValue: 0, MaxValue: 100, Step: null, Unit: "%");
    }

    private static FlatExpose? PeekExpose(List<FlatExpose> exposes, string property) =>
        exposes.FirstOrDefault(e => e.Property == property);

    private static DiscoveredNumericFeature NumericFeatureOf(FlatExpose e, string defaultLabel) =>
        new(e.Property!, e.Label ?? defaultLabel, e.IsControllable, e.Min, e.Max, e.Step, e.Unit);

    private static DiscoveredNumericFeature? ConsumeBrightnessNumeric(List<FlatExpose> exposes)
    {
        var e = exposes.FirstOrDefault(e => e.Property == "brightness" && !e.Consumed);
        if (e == null) return null;
        e.Consumed = true;

        var vendorMax = (int)(e.Max ?? UnitConverters.DefaultVendorBrightnessMax);
        if (vendorMax <= 0) vendorMax = UnitConverters.DefaultVendorBrightnessMax;

        double? minPercent = e.Min is { } lo ? UnitConverters.VendorBrightnessToPercent(lo, vendorMax) : null;
        double? maxPercent = e.Max is { } ? UnitConverters.VendorBrightnessToPercent(e.Max.Value, vendorMax) : null;

        return new DiscoveredNumericFeature(
            e.Property!, e.Label ?? "Brightness", e.IsControllable, minPercent, maxPercent, Step: null, Unit: null);
    }

    private static bool IsColorComposite(FlatExpose e) =>
        e.Type == "composite" && e.Name is "color_xy" or "color_hs";

    private static readonly HashSet<string> ColorCompositeMembers = new(StringComparer.Ordinal) { "x", "y", "hue", "saturation" };

    private static DiscoveredColorFeature? ConsumeColor(List<FlatExpose> exposes)
    {
        var composites = exposes.Where(e => IsColorComposite(e) && !e.Consumed).ToList();
        if (composites.Count == 0) return null;

        foreach (var composite in composites)
            composite.Consumed = true;
        foreach (var member in exposes.Where(e => e.Property is { } p && ColorCompositeMembers.Contains(p)))
            member.Consumed = true;

        var colorProperty = composites[0].Property!;
        return new DiscoveredColorFeature(
            Zigbee2MqttColor.MemberKey(colorProperty, "r"), Zigbee2MqttColor.MemberKey(colorProperty, "g"), Zigbee2MqttColor.MemberKey(colorProperty, "b"),
            composites[0].Label ?? "Color", composites.Any(c => c.IsControllable));
    }

    private static DiscoveredNumericFeature? ConsumeColorTempNumeric(List<FlatExpose> exposes)
    {
        var e = exposes.FirstOrDefault(e => e.Property == "color_temp" && !e.Consumed);
        if (e == null) return null;
        e.Consumed = true;

        double? minKelvin = e.Max is > 0 ? UnitConverters.MiredsToKelvin(e.Max.Value) : null;
        double? maxKelvin = e.Min is > 0 ? UnitConverters.MiredsToKelvin(e.Min.Value) : null;

        return new DiscoveredNumericFeature(
            e.Property!, e.Label ?? "Color Temperature", e.IsControllable, minKelvin, maxKelvin, Step: null, Unit: null);
    }

    private static DiscoveredEnumFeature? ConsumeEffect(List<FlatExpose> exposes)
    {
        var e = exposes.FirstOrDefault(e => e.Property == "effect" && !e.Consumed);
        if (e == null || e.Values == null || e.Values.Count == 0) return null;
        e.Consumed = true;
        return new DiscoveredEnumFeature(e.Property!, e.Label ?? "Effect", e.IsControllable, e.Values.ToArray());
    }

    private static DiscoveredEnumFeature? ConsumeEnum(
        List<FlatExpose> exposes, string property, string defaultLabel, ValueMap<string> canonicalMap)
    {
        var e = exposes.FirstOrDefault(e => e.Property == property && !e.Consumed);
        if (e == null || e.Values == null) return null;
        e.Consumed = true;

        var canonicalTokens = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var vendorValue in e.Values)
        {
            if (canonicalMap.TryMap(vendorValue, out var canonical) && seen.Add(canonical))
            {
                canonicalTokens.Add(canonical);
            }
        }

        return new DiscoveredEnumFeature(e.Property!, e.Label ?? defaultLabel, e.IsControllable, canonicalTokens);
    }

    private static DiscoveredTextFeature? ConsumeText(List<FlatExpose> exposes, string property, string defaultLabel)
    {
        var e = exposes.FirstOrDefault(e => e.Property == property && !e.Consumed);
        if (e == null) return null;
        e.Consumed = true;
        return new DiscoveredTextFeature(e.Property!, e.Label ?? defaultLabel, e.IsControllable);
    }

    private static DiscoveredSceneControllerDevice MapSceneController(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var actionExpose = exposes.FirstOrDefault(e => e.Property == "action");
        IReadOnlyList<string> availableEventTypes = [];
        if (actionExpose != null)
        {
            actionExpose.Consumed = true;
            availableEventTypes = actionExpose.Values?.ToList() ?? [];
        }

        return new DiscoveredSceneControllerDevice(
            sourceId, friendlyName, sourceTopic,
            availableEventTypes,
            MapUnmapped(exposes));
    }

    private static List<DiscoveredUnmappedProperty> MapUnmapped(List<FlatExpose> exposes)
    {
        return exposes.Where(e => !e.Consumed && e.Property != null)
                      .Select(e => new DiscoveredUnmappedProperty(
                          e.Property!,
                          e.Label ?? e.Property!,
                          e.IsControllable,
                          e.Type ?? "text",
                          null,
                          e.Values,
                          e.Unit,
                          null))
                      .ToList();
    }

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

    private static IReadOnlyCollection<string>? ParseAllowedValues(JsonElement element)
    {
        var values = new List<string>();

        if (element.TryGetProperty("values", out var valuesEl) && valuesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var v in valuesEl.EnumerateArray())
            {
                var s = v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    values.Add(s);
                }
            }
        }
        else
        {
            foreach (var key in new[] { "value_on", "value_off", "value_toggle" })
            {
                var s = TryReadString(element, key);
                if (!string.IsNullOrWhiteSpace(s))
                {
                    values.Add(s);
                }
            }
        }

        return values.Count > 0 ? values : null;
    }

    public static bool ParseOnline(string payload)
    {
        var value = payload.Trim();

        if (value.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(value);
                if (doc.RootElement.TryGetProperty(StateKey, out var stateProp))
                {
                    var stateStr = stateProp.ValueKind == JsonValueKind.String ? stateProp.GetString() : stateProp.ToString();
                    return string.Equals(stateStr, OnlineState, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (JsonException) { }
            return false;
        }

        return string.Equals(value.Trim('"'), OnlineState, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly long MaxEpochMilliseconds = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    public static DateTimeOffset? TryParseLastSeen(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("last_seen", out var lastSeen))
            {
                return null;
            }

            if (lastSeen.ValueKind == JsonValueKind.Number)
            {
                return lastSeen.TryGetInt64(out var epochMs) && epochMs >= 0 && epochMs <= MaxEpochMilliseconds
                    ? DateTimeOffset.FromUnixTimeMilliseconds(epochMs)
                    : null;
            }

            if (lastSeen.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var raw = lastSeen.GetString();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto) ||
                DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dto))
            {
                return dto;
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private static string NormalizeKey(string name) =>
        name.Trim().ToLowerInvariant();

    private static string BuildDisplayName(string name)
    {
        var parts = NormalizeKey(name).Split(['-', '_', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(' ', parts.Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
    }

    private static string? TryReadString(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return prop.GetString();
    }

    private static int? TryReadInt32(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName, out var prop)
        && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var value)
            ? value
            : null;

    private static double? TryReadFiniteDouble(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName, out var prop)
        && prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var value) && double.IsFinite(value)
            ? value
            : null;

    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct)
    {
        var bridgeOnline = _connection is { IsConnected: true } && GetHealth().Status == PluginHealthStatus.Healthy;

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

    [LoggerMessage(Level = LogLevel.Information, Message = "[Zigbee2Mqtt:{InstanceId}] This replica holds the MQTT ingest lease and connects to {Host}:{Port}.")]
    private static partial void LogHoldsIngestLease(ILogger logger, Guid instanceId, string? host, int port);

    [LoggerMessage(Level = LogLevel.Information, Message = "[Zigbee2Mqtt:{InstanceId}] Resync triggered — resubscribed to bridge/devices.")]
    private static partial void LogResyncTriggered(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[Zigbee2Mqtt:{InstanceId}] SendDeviceCommandAsync (typed): sourceId={SourceId}, deviceType={DeviceType}, payload={Payload}")]
    private static partial void LogTypedCommandSent(ILogger logger, Guid instanceId, string sourceId, DeviceType deviceType, string payload);
}

public sealed class MqttNotConnectedException(string message) : Exception(message);
