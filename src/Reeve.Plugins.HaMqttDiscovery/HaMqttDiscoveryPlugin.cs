using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.Plugins.HaMqttDiscovery.Mqtt;

namespace Reeve.Plugins.HaMqttDiscovery;

public sealed partial class HaMqttDiscoveryPlugin : IInputPlugin, IPluginDiagnostics
{
    private static readonly HashSet<string> JsonLightKeys = new(StringComparer.Ordinal) { "state", "brightness", "color_temp", "color", "effect", "transition", "flash", "white" };

    private readonly Guid _instanceId;
    private readonly string _host;
    private readonly string? _hostProblem;
    private readonly int _port;
    private readonly string _discoveryPrefix;
    private readonly string? _username;
    private readonly string? _password;
    private readonly IPluginConnectionOwnership? _ownership;
    private readonly bool _useTls;
    private readonly bool _useMqtt5;
    private readonly string? _caFilePath;
    private readonly int? _commandExpirySeconds;
    private readonly HaCommandTopicPolicy? _commandTopics;
    private readonly object _refusedCommandTopicsLock = new();
    private readonly List<string> _recentRefusedCommandTopics = [];
    private long _refusedCommandTopicCount;

    private const int MaxLoggedPayloadLength = 4096;

    /// <summary>
    /// The most distinct refusals kept for the diagnostics, newest last; a refusal seen again moves to the end
    /// instead of taking a second place.
    /// </summary>
    internal const int MaxRecentRefusedCommandTopics = 32;
    private readonly IPluginHostServices _hostServices;
    private readonly ILogger _logger;
    private HaDeviceRegistry _registry;
    private readonly HaChannelNumberMap _channelNumbers = new();
    private readonly ISettingsStoreAccess? _settingsStore;
    private const string ChannelMapSettingKey = "ha-mqtt-discovery-channel-numbers";
    private readonly ConcurrentDictionary<string, Dictionary<string, string>> _deviceStateCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _awaitingSave = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _publishLock = new(1, 1);
    private readonly SemaphoreSlim _retainedFlushLock = new(1, 1);
    private readonly SemaphoreSlim _channelMapPersistLock = new(1, 1);
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private readonly object _retainedConfigsLock = new();
    private readonly Dictionary<string, IReadOnlyList<HaDeviceComponent>> _deviceComponents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(string Type, string Node, string Object, string Payload)>> _retainedConfigs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The number of configs in <see cref="_retainedConfigs"/>, kept under <see cref="_retainedConfigsLock"/>. Every
    /// path that adds or removes an entry updates it; a device's list leaves the dictionary only once it is empty,
    /// or with all others in a clear.
    /// </summary>
    private int _retainedConfigCount;
    private bool _retainedOverflowLogged;

    /// <summary>The most discovery configs buffered across all devices while retained bursts settle.</summary>
    internal const int MaxRetainedConfigs = HaDeviceRegistry.MaxComponents;
    private readonly HashSet<string> _retainedRemovalTombstones = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RetainedBurst> _retainedBurstDevices = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RetainedDevicePhase> _retainedDevicePhases = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _flushRetryCts;
    private Task? _flushRetryLoop;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private CancellationTokenSource _tenureCts;
    private CancellationToken _tenureToken;
    private CancellationTokenSource? _retainedSettleCts;
    private Task? _retainedSettleTask;
    private readonly Dictionary<Task, CancellationTokenSource> _retainedSettleTasks = [];
    private long _retainedSettleGeneration;
    private readonly TimeSpan _retainedSettleQuiet;
    private readonly TimeSpan _retainedSettleMaximum;
    private DateTimeOffset _retainedLastBuffered;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _deviceTopics = new(StringComparer.Ordinal);
    private CancellationTokenSource? _ownershipCts;
    private Task? _ownershipLoop;
    private volatile bool _started;
    private volatile bool _holdsLease;
    private volatile PluginHealthReport? _standbyHealth;
    private volatile bool _stopped;
    private bool _disposed;

    private enum RetainedDevicePhase { Buffering, Flushing, Live }

    private sealed class RetainedBurst(DateTimeOffset deadline)
    {
        public DateTimeOffset Deadline { get; } = deadline;

        public bool Settled { get; set; }

        public bool Unflushed { get; set; }
    }

    private const string IngestResourceId = "mqtt-ingest";

    internal TimeSpan OwnershipInterval { get; init; } = TimeSpan.FromSeconds(10);

    internal TimeSpan LeaseProbeInterval { get; init; } = TimeSpan.FromSeconds(5);

    internal bool Ingesting => _connection is not null;

    private volatile IMqttConnection? _connection;

    public HaMqttDiscoveryPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
        : this(instanceId, config, hostServices, TimeProvider.System) { }

    internal HaMqttDiscoveryPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices, TimeProvider timeProvider)
    {
        _instanceId = instanceId;
        _hostServices = hostServices;
        _timeProvider = timeProvider;
        _logger = hostServices.Logger;
        _settingsStore = hostServices.TryGet<ISettingsStoreAccess>();
        _tenureCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _tenureToken = _tenureCts.Token;

        var host = config.TryGetValue("Host", out var h) ? h.Trim() : string.Empty;
        _host = host is ['[', .., ']'] ? host[1..^1] : host;
        _hostProblem = host.Length == 0
            ? "Host: enter the address of the MQTT broker your devices publish to."
            : Uri.CheckHostName(_host) == UriHostNameType.Unknown
                ? "Host: enter just the broker's address, e.g. 192.168.1.20, with no mqtt://, port or path. The port goes in Port."
                : null;
        _discoveryPrefix = (config.TryGetValue("DiscoveryPrefix", out var dp) ? dp : "homeassistant").Trim('/');
        _hostProblem ??= DiscoveryPrefixProblem(_discoveryPrefix);
        _commandTopics = HaCommandTopicPolicy.Create(
            config.GetValueOrDefault(HaCommandTopicPolicy.ConfigKey), _discoveryPrefix, out var commandTopicsProblem);
        _hostProblem ??= commandTopicsProblem;
        _registry = new HaDeviceRegistry(_channelNumbers, _discoveryPrefix);
        _username = config.TryGetValue("Username", out var u) && !string.IsNullOrWhiteSpace(u) ? u : null;
        _password = config.TryGetValue("Password", out var pw) && !string.IsNullOrWhiteSpace(pw) ? pw : null;
        _ownership = hostServices.TryGet<IPluginConnectionOwnership>();
        _useTls = config.TryGetValue("UseTls", out var tls) && bool.TryParse(tls, out var tlsVal) && tlsVal;
        _useMqtt5 = config.TryGetValue("UseMqtt5", out var m5) && bool.TryParse(m5, out var m5Val) && m5Val;
        _caFilePath = config.TryGetValue("CaFile", out var ca) && !string.IsNullOrWhiteSpace(ca) ? ca : null;
        _port = config.TryGetValue("Port", out var p) && int.TryParse(p, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var pv) ? pv : (_useTls ? 8883 : 1883);
        _commandExpirySeconds = config.TryGetValue("CommandExpirySeconds", out var ce) && int.TryParse(ce, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var ceVal)
            ? (ceVal > 0 ? ceVal : null)
            : 60;
        _retainedSettleQuiet = config.TryGetValue("RetainedConfigSettleSeconds", out var settle) && double.TryParse(settle, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromSeconds(2);
        _retainedSettleMaximum = config.TryGetValue("RetainedConfigSettleMaximumSeconds", out var maximum) && double.TryParse(maximum, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var maximumSeconds) && maximumSeconds > 0
            ? TimeSpan.FromSeconds(maximumSeconds)
            : TimeSpan.FromSeconds(30);
    }

    internal static string? DiscoveryPrefixProblem(string prefix) =>
        prefix.IndexOfAny(['+', '#', '\0']) >= 0 || prefix.StartsWith('$')
            ? "DiscoveryPrefix: enter a plain topic prefix such as homeassistant, without the MQTT wildcards + or # and not starting with $."
            : null;

    private bool IsFollower => _ownership is not null && !_holdsLease;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _startLock.WaitAsync(cancellationToken);
        try
        {
            if (_started) return;

            if (_hostProblem is not null)
            {
                _logger.LogWarning("[HaDiscovery:{Id}] This instance is not configured: {Problem}", _instanceId, _hostProblem);
                return;
            }

            if (_settingsStore is null)
                _logger.LogWarning("[HaDiscovery:{Id}] Settings store is unavailable; channel numbers will not survive restart.", _instanceId);
            _stopped = false;

            if (_ownership is null)
            {
                await OpenConnectionAsync(cancellationToken);
            }
            else
            {
                _ownershipCts = new CancellationTokenSource();
                var token = _ownershipCts.Token;
                _ownershipLoop = Task.Run(() => OwnConnectionAsync(token), CancellationToken.None);
            }

            _started = true;
        }
        finally
        {
            _startLock.Release();
        }
    }

    public bool SupportsRedescribe => true;

    public async ValueTask<RedescribeResult> RedescribeDeviceAsync(string sourceId, RedescribeOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (options.Interview)
            return new RedescribeResult.NotSupported("Home Assistant MQTT discovery does not support interviews.");
        if (IsFollower)
            return new RedescribeResult.NotOwner();
        if (_registry.ConfigsParsed == 0)
            return new RedescribeResult.NotSupported("HA MQTT discovery is waiting for retained discovery configs.");
        lock (_retainedConfigsLock)
            if (_retainedBurstDevices.ContainsKey(sourceId))
                return new RedescribeResult.NotSupported("HA MQTT discovery is waiting for the retained config burst to settle.");
        if (_registry.TryGetDiscoveredDevice(sourceId, out var device) && device is not null)
            return new RedescribeResult.Described([device]);
        return new RedescribeResult.Unreachable($"No Home Assistant discovery config is known for '{sourceId}'.");
    }

    private async Task PersistChannelNumbersAsync(CancellationToken ct)
    {
        if (_settingsStore is null) return;
        await _channelMapPersistLock.WaitAsync(ct);
        try
        {
            var json = _channelNumbers.Serialize();
            var storedJson = await _settingsStore.WithSettingsStoreAsync(
                (store, token) => store.GetValueAsync(_instanceId.ToString("N"), ChannelMapSettingKey, HaJson.Default.String, token), ct);
            var storedMap = HaChannelNumberMap.Deserialize(storedJson);
            _channelNumbers.MergeFrom(storedMap);
            json = _channelNumbers.Serialize();
            if (string.Equals(json, storedJson, StringComparison.Ordinal)) return;
            await _settingsStore.WithSettingsStoreAsync(
                (store, token) => store.SaveValueAsync(_instanceId.ToString("N"), ChannelMapSettingKey, json, HaJson.Default.String, DateTimeOffset.UtcNow, token), ct);
        }
        finally
        {
            _channelMapPersistLock.Release();
        }
    }

    private async Task MergeStoredChannelNumbersAsync(CancellationToken ct)
    {
        if (_settingsStore is null) return;
        string? json;
        try
        {
            json = await _settingsStore.WithSettingsStoreAsync(
                (store, token) => store.GetValueAsync(_instanceId.ToString("N"), ChannelMapSettingKey, HaJson.Default.String, token), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ChannelMapUnreadableException(ex);
        }
        if (string.IsNullOrWhiteSpace(json))
            LogNoSavedChannelMap(_logger, _instanceId);
        var stored = HaChannelNumberMap.Deserialize(json, out var corrupt);
        if (corrupt)
            LogCorruptChannelMap(_logger, _instanceId);
        _channelNumbers.MergeFrom(stored);
    }

    private sealed class ChannelMapUnreadableException(Exception inner)
        : Exception($"The saved channel-number map could not be read: {inner.Message}", inner);

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _startLock.WaitAsync(cancellationToken);
        try
        {
            await StopCoreAsync();
        }
        finally
        {
            _startLock.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        _started = false;
        _stopped = true;

        if (_ownershipCts is not null)
        {
            await _ownershipCts.CancelAsync();
            if (_ownershipLoop is not null) await AwaitShutdownTaskAsync(_ownershipLoop, "connection ownership");
            _ownershipCts.Dispose();
            _ownershipCts = null;
            _ownershipLoop = null;
        }

        await CloseConnectionAsync();
    }

    public Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (IsFollower)
            return _ownership!.TriggerResyncOnHolderAsync(IngestResourceId, cancellationToken);
        return RepublishBirthAsync(_connection, cancellationToken);
    }

    private async Task RepublishBirthAsync(IMqttConnection? candidate, CancellationToken cancellationToken)
    {
        var connection = Connected(candidate);
        LogResyncTriggered(_logger, _instanceId);
        await connection.PublishAsync(
            new MqttOutboundMessage($"{_discoveryPrefix}/status", "online", MqttReliability.AtLeastOnce, Retain: true),
            cancellationToken);
    }

    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
    {
        if (IsFollower)
            return _ownership!.SendDeviceCommandToHolderAsync(IngestResourceId, deviceSourceId, commandName, payloadJson, cancellationToken);
        return PublishRawCommandAsync(_connection, deviceSourceId, payloadJson, cancellationToken);
    }

    private async Task PublishRawCommandAsync(IMqttConnection? candidate, string deviceSourceId, string payloadJson, CancellationToken cancellationToken)
    {
        var connection = Connected(candidate);
        if (!_registry.TryGetCommandRoutes(deviceSourceId, out var routes) || routes is null)
            throw NoCommandRoutes(deviceSourceId);

        Dictionary<string, JsonElement> payload;
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            payload = doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"The command payload for HA device '{deviceSourceId}' is not a JSON object.", nameof(payloadJson), ex);
        }

        var commands = new List<HaMqttCommand>();
        lock (routes)
        {
            if (routes.TryGetValue(HaMqttCommandTranslator.JsonLightCommandKey, out var jsonLightRoute)
                && payload.Keys.Where(JsonLightKeys.Contains).ToArray() is { Length: > 0 } lightKeys)
            {
                var lightCommand = new JsonObject();
                foreach (var key in lightKeys)
                    lightCommand[key] = JsonNode.Parse(payload[key].GetRawText());
                commands.Add(new HaMqttCommand(jsonLightRoute.CommandTopic, lightCommand.ToJsonString()));
                foreach (var key in lightKeys)
                    payload.Remove(key);
            }

            foreach (var (key, value) in payload)
            {
                if (!routes.TryGetValue(key, out var route))
                    throw new NotSupportedException($"HA device '{deviceSourceId}' has no command topic for '{key}', so nothing was published.");
                commands.Add(new HaMqttCommand(route.CommandTopic, route.Render(BuildMqttPayload(value, route))));
            }
        }

        if (commands.Count == 0)
            throw new NotSupportedException($"The command for HA device '{deviceSourceId}' carries no value, so nothing was published.");
        EnsureCommandTopicsAllowed(deviceSourceId, commands.Select(command => command.CommandTopic));

        await _publishLock.WaitAsync(cancellationToken);
        try
        {
            foreach (var (topic, mqttPayload) in commands)
            {
                await PublishCommandAsync(connection, topic, mqttPayload, cancellationToken);
                if (_logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug("[HaDiscovery:{Id}] Published raw command for {DeviceId} to {Topic}: {Payload}.",
                        _instanceId, HaLogText.Safe(deviceSourceId), HaLogText.Safe(topic), HaLogText.Safe(mqttPayload, MaxLoggedPayloadLength));
            }
        }
        finally
        {
            _publishLock.Release();
        }
    }

    public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (IsFollower)
            return _ownership!.SendDeviceCommandToHolderAsync(IngestResourceId, deviceSourceId, command, cancellationToken);
        return PublishTypedCommandAsync(_connection, deviceSourceId, command, cancellationToken);
    }

    private async Task PublishTypedCommandAsync(IMqttConnection? candidate, string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        var connection = Connected(candidate);
        if (!_registry.TryGetDiscoveredDevice(deviceSourceId, out var discovered) || discovered is null
            || !_registry.TryGetCommandRoutes(deviceSourceId, out var registryRoutes) || registryRoutes is null)
        {
            throw NoCommandRoutes(deviceSourceId);
        }

        Dictionary<string, HaCommandRoute> routes;
        lock (registryRoutes)
        {
            routes = registryRoutes.ToDictionary(
                kvp => kvp.Key,
                kvp => kvp.Value,
                StringComparer.OrdinalIgnoreCase);
        }

        var commands = HaMqttCommandTranslator.Translate(command, discovered, routes);
        EnsureCommandTopicsAllowed(deviceSourceId, commands.Select(c => c.CommandTopic));

        await _publishLock.WaitAsync(cancellationToken);
        try
        {
            foreach (var (topic, payload) in commands)
            {
                await PublishCommandAsync(connection, topic, payload, cancellationToken);
                if (_logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug("[HaDiscovery:{Id}] Published typed command for {DeviceId} to {Topic}: {Payload}.",
                        _instanceId, HaLogText.Safe(deviceSourceId), HaLogText.Safe(topic), HaLogText.Safe(payload, MaxLoggedPayloadLength));
            }
        }
        finally
        {
            _publishLock.Release();
        }
    }

    private static IMqttConnection Connected(IMqttConnection? connection) =>
        connection is { IsConnected: true }
            ? connection
            : throw new InvalidOperationException("MQTT client is not connected.");

    private static KeyNotFoundException NoCommandRoutes(string deviceSourceId) =>
        new($"No Home Assistant discovery record with command topics for '{deviceSourceId}'; the command was not published.");

    public bool SupportsTypedCommands => true;

    private Task PublishCommandAsync(IMqttConnection connection, string topic, string payload, CancellationToken cancellationToken)
    {
        return connection.PublishAsync(
            new MqttOutboundMessage(topic, payload, MqttReliability.AtLeastOnce, Retain: false,
                ExpirySeconds: _commandExpirySeconds),
            cancellationToken);
    }

    public PluginHealthReport GetHealth()
    {
        var now = DateTimeOffset.UtcNow;
        if (_hostProblem is not null)
        {
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, _hostProblem, now);
        }

        if (!_started)
        {
            return new PluginHealthReport(PluginHealthStatus.Unknown, "Not started.", now);
        }

        if (IsFollower)
        {
            return _standbyHealth
                ?? new PluginHealthReport(PluginHealthStatus.Unknown, "Waiting for the ingest lease.", now);
        }

        if (_connection is not { IsConnected: true })
            return new PluginHealthReport(PluginHealthStatus.Degraded, $"Connecting to MQTT broker {_host}:{_port}.", now);

        var held = _awaitingSave.Count;
        return held > 0
            ? new PluginHealthReport(PluginHealthStatus.Degraded, $"{held} device(s) wait for their channel numbers to be saved; they are published once the save succeeds.", now)
            : new PluginHealthReport(PluginHealthStatus.Healthy, $"Connected to {_host}:{_port}.", now);
    }

    private static PluginHealthReport Standby(PluginHealthStatus status, string message) =>
        new(status, message, DateTimeOffset.UtcNow);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        await _startLock.WaitAsync();
        try
        {
            await StopCoreAsync();
        }
        finally
        {
            _startLock.Release();
        }

        _stopped = true;
        await _lifetimeCts.CancelAsync();
        _publishLock.Dispose();
        _startLock.Dispose();
        _tenureCts.Dispose();
        _lifetimeCts.Dispose();
    }

    private async Task OwnConnectionAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var pause = OwnershipInterval;
            try
            {
                var lease = await TryAcquireIngestLeaseAsync(cancellationToken);
                if (lease is not null)
                {
                    await using (lease)
                    {
                        _holdsLease = true;
                        _standbyHealth = null;
                        if (await HoldConnectionAsync(lease, cancellationToken))
                            pause = TimeSpan.Zero;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[HaDiscovery:{Id}] The ingest lease loop failed; it releases what it holds and retries.", _instanceId);
                _standbyHealth = Standby(PluginHealthStatus.Degraded, $"The ingest lease loop failed ({ex.GetType().Name}); retrying.");
            }
            finally
            {
                _holdsLease = false;
            }

            if (pause <= TimeSpan.Zero) continue;
            try
            {
                await Task.Delay(pause, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<IPluginConnectionLease?> TryAcquireIngestLeaseAsync(CancellationToken cancellationToken)
    {
        IPluginConnectionLease? lease;
        try
        {
            lease = await _ownership!.TryAcquireAsync(IngestResourceId, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "[HaDiscovery:{Id}] The MQTT ingest lease could not be acquired; retrying.", _instanceId);
            _standbyHealth = Standby(PluginHealthStatus.Degraded, $"The ingest lease could not be checked ({ex.GetType().Name}); retrying.");
            return null;
        }

        if (lease is null)
            _standbyHealth = Standby(PluginHealthStatus.Healthy, "Standby: this replica does not hold the ingest lease and holds no broker connection.");
        return lease;
    }

    private bool _leaseLossLogged;

    private async Task<bool> HoldConnectionAsync(IPluginConnectionLease lease, CancellationToken cancellationToken)
    {
        using var tenure = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Lost);
        try
        {
            try
            {
                await OpenConnectionAsync(tenure.Token);
            }
            catch (ChannelMapUnreadableException ex)
            {
                _logger.LogWarning(ex, "[HaDiscovery:{Id}] The saved channel-number map could not be read; this replica does not ingest without it, releases the ingest lease and takes it again later.", _instanceId);
                _standbyHealth = Standby(PluginHealthStatus.Unhealthy, ex.Message);
                return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "[HaDiscovery:{Id}] The broker connection could not be opened; the ingest lease is released and taken again later.", _instanceId);
                _standbyHealth = Standby(PluginHealthStatus.Unhealthy, $"Could not connect to the MQTT broker {_host}:{_port}: {ex.Message}");
                return false;
            }

            LogHoldsIngestLease(_logger, _instanceId, _host, _port);

            while (true)
            {
                await Task.Delay(LeaseProbeInterval, tenure.Token);

                bool stillOwned;
                Exception? probeFailure = null;
                try
                {
                    stillOwned = await lease.IsStillOwnedAsync(tenure.Token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    probeFailure = ex;
                    stillOwned = false;
                }

                if (!stillOwned)
                {
                    LogLeaseLost(probeFailure);
                    return true;
                }

                _leaseLossLogged = false;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogLeaseLost(null);
            return true;
        }
        finally
        {
            await CloseConnectionAsync();
        }
    }

    private void LogLeaseLost(Exception? probeFailure)
    {
        _standbyHealth = Standby(PluginHealthStatus.Healthy, "Standby: this replica lost the ingest lease and holds no broker connection.");
        var level = _leaseLossLogged ? LogLevel.Debug : LogLevel.Warning;
        if (probeFailure is not null)
            LogLeaseProbeFailed(_logger, level, probeFailure, _instanceId);
        LogLeaseLostNotice(_logger, level, _instanceId);
        _leaseLossLogged = true;
    }

    private async Task OpenConnectionAsync(CancellationToken cancellationToken)
    {
        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            if (_connection is not null) return;

            ForgetIngestedState();
            await MergeStoredChannelNumbersAsync(cancellationToken);

            var connection = (_hostServices.TryGet<IMqttBroker>() ?? new MqttNetBroker(_hostServices, _instanceId)).Open(new MqttConnectionOptions(
                Role: "ha-mqtt-discovery",
                Host: _host,
                Port: _port,
                Will: new MqttWill($"{_discoveryPrefix}/status", "offline", MqttReliability.AtLeastOnce, Retain: true),
                Birth: new MqttBirth($"{_discoveryPrefix}/status", "online", MqttReliability.AtLeastOnce, Retain: true),
                UseTls: _useTls,
                UseMqtt5: _useMqtt5,
                Username: _username,
                Password: _password,
                CaFilePath: _caFilePath));

            if (_tenureCts.IsCancellationRequested)
            {
                _tenureCts.Dispose();
                _tenureCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
                _tenureToken = _tenureCts.Token;
            }

            _connection = connection;
            await connection.ConnectAsync(cancellationToken);
            await SubscribeDiscoveryAsync(connection, cancellationToken);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private async Task CloseConnectionAsync()
    {
        await _connectionLock.WaitAsync();
        try
        {
            _holdsLease = false;
            var connection = _connection;
            _connection = null;

            await _tenureCts.CancelAsync();
            await StopRetainedWorkAsync();

            if (connection is not null)
            {
                try
                {
                    await connection.DisposeAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[HaDiscovery:{Id}] Closing the MQTT connection failed.", _instanceId);
                }
            }

            ForgetIngestedState();
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private void ForgetIngestedState()
    {
        lock (_retainedConfigsLock)
        {
            _retainedConfigs.Clear();
            _retainedConfigCount = 0;
            _retainedOverflowLogged = false;
            _retainedRemovalTombstones.Clear();
            _retainedBurstDevices.Clear();
            _retainedDevicePhases.Clear();
            _retainedSettleCts = null;
        }

        lock (_deviceComponents)
            _deviceComponents.Clear();
        _deviceTopics.Clear();
        _deviceStateCache.Clear();
        _awaitingSave.Clear();
        _registry = new HaDeviceRegistry(_channelNumbers, _discoveryPrefix);
    }

    private async Task StopRetainedWorkAsync()
    {
        Task retainedSettle;
        lock (_retainedConfigsLock)
        {
            foreach (var cts in _retainedSettleTasks.Values) cts.Cancel();
            retainedSettle = Task.WhenAll(_retainedSettleTasks.Keys.ToArray());
        }
        await AwaitShutdownTaskAsync(retainedSettle, "retained settle");
        await StopFlushRetryAsync();
    }

    private async Task SubscribeDiscoveryAsync(IMqttConnection connection, CancellationToken cancellationToken)
    {
        foreach (var filter in ConfigFilters())
        {
            await connection.SubscribeAsync(
                new MqttSubscription(filter, MqttReliability.AtLeastOnce,
                    (inbound, ct) => HandleAsync(connection, inbound, ct)),
                cancellationToken);
        }
    }

    private Task HandleAsync(IMqttConnection connection, MqttInboundMessage inbound, CancellationToken cancellationToken) =>
        ReferenceEquals(_connection, connection)
            ? ProcessMessageAsync(inbound.Topic, inbound.Payload, inbound.Retain, cancellationToken)
            : Task.CompletedTask;

    private string[] ConfigFilters() => [$"{_discoveryPrefix}/+/+/config", $"{_discoveryPrefix}/+/+/+/config"];

    private async Task UnsubscribeDroppedTopicsAsync(CancellationToken cancellationToken)
    {
        var dropped = _registry.DrainDroppedTopics();
        if (dropped.Count == 0) return;
        foreach (var topic in dropped)
            _deviceTopics.TryRemove(topic, out _);
        if (_connection is not { } connection) return;
        foreach (var topic in dropped)
        {
            try
            {
                await connection.UnsubscribeAsync(topic, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(ex, "[HaDiscovery:{Id}] Could not unsubscribe from topic {Topic}; the next reconnect drops it.", _instanceId, HaLogText.Safe(topic));
                }
            }
        }
    }

    private async Task SubscribeDeviceTopicAsync(IMqttConnection connection, string topic, CancellationToken cancellationToken)
    {
        try
        {
            var isAvailabilityTopic = _registry.TryGetAvailabilityEntry(topic, out _);
            await connection.SubscribeAsync(
                new MqttSubscription(topic, MqttReliability.AtLeastOnce,
                    (inbound, ct) => HandleAsync(connection, inbound, ct)),
                cancellationToken);
            LogTopicSubscribed(_logger, _instanceId, isAvailabilityTopic ? "availability" : "state", topic);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[HaDiscovery:{Id}] Failed to subscribe to topic {Topic}.", _instanceId, topic);
        }
    }

    internal async Task ProcessMessageAsync(string topic, string payload, bool retained, CancellationToken cancellationToken)
    {
        var receivedAtUtc = DateTimeOffset.UtcNow;
        if (string.IsNullOrWhiteSpace(topic)) return;
        if (_registry.TryGetAvailabilityEntry(topic, out var availEntry) && availEntry is not null)
        {
            if (HaStateIngest.Availability(availEntry, payload) is not { } online)
            {
                LogAvailabilityPayloadIgnored(_logger, _instanceId, topic);
                return;
            }
            foreach (var deviceSourceId in availEntry.DeviceSourceIds)
            {
                await _hostServices.DeviceEvents.DeviceAvailabilityChangedAsync(deviceSourceId, online, cancellationToken);
            }
            return;
        }

        if (_registry.TryGetStateEntries(topic, out var stateEntries))
        {
            await ProcessStateMessageAsync(stateEntries, payload, receivedAtUtc, retained, cancellationToken);
            return;
        }

        if (IsDiscoveryTopic(topic, out var componentType, out var nodeId, out var objectId))
        {
            var limit = string.Equals(componentType, DeviceDiscoveryType, StringComparison.OrdinalIgnoreCase)
                ? HaDiscoveryPayload.MaxPayloadChars
                : HaDiscoveryPayload.MaxComponentConfigChars;
            if (payload.Length > limit)
            {
                _logger.LogWarning("[HaDiscovery:{Id}] Ignored the discovery config on {Topic}: it is {Length} characters long, over the limit of {Limit}.",
                    _instanceId, HaLogText.Safe(topic), payload.Length, limit);
                return;
            }
            if (string.Equals(componentType, DeviceDiscoveryType, StringComparison.OrdinalIgnoreCase))
                await ProcessDeviceDiscoveryMessageAsync(nodeId, objectId, payload, cancellationToken, retained);
            else
                await ProcessDiscoveryMessageAsync(componentType, nodeId, objectId, payload, cancellationToken, retained);
        }
    }

    private const string DeviceDiscoveryType = "device";

    private async Task ProcessDeviceDiscoveryMessageAsync(string nodeId, string objectId, string payload, CancellationToken cancellationToken, bool retained)
    {
        if (_stopped) return;
        var deviceKey = string.IsNullOrEmpty(nodeId) ? objectId : $"{nodeId}_{objectId}";
        IReadOnlyList<HaDeviceComponent> components = [];
        if (!string.IsNullOrWhiteSpace(payload) && payload.Trim() is not ("{}" or "null"))
        {
            if (HaDiscoveryPayload.SplitDevice(payload, out var refusal) is not { } split)
            {
                if (refusal is not null)
                    _logger.LogWarning("[HaDiscovery:{Id}] Ignored device discovery config {NodeId}/{ObjectId}: {Refusal}.",
                        _instanceId, HaLogText.Safe(nodeId), HaLogText.Safe(objectId), refusal);
                else
                    _logger.LogWarning("[HaDiscovery:{Id}] Failed to parse device discovery config {NodeId}/{ObjectId}: it needs a 'cmps' map whose components each name their platform.",
                        _instanceId, HaLogText.Safe(nodeId), HaLogText.Safe(objectId));
                return;
            }
            components = split;
        }

        IReadOnlyList<HaDeviceComponent> previous;
        lock (_deviceComponents)
        {
            previous = _deviceComponents.GetValueOrDefault(deviceKey) ?? [];
            var kept = components.Where(component => component.Config is not null)
                .Select(component => component with { Config = null })
                .ToList();
            if (kept.Count > 0 && previous.Count == 0 && _deviceComponents.Count >= MaxDeviceConfigs)
            {
                _logger.LogWarning("[HaDiscovery:{Id}] Ignored device discovery config {NodeId}/{ObjectId}: an instance tracks at most {Limit} device configs.",
                    _instanceId, HaLogText.Safe(nodeId), HaLogText.Safe(objectId), MaxDeviceConfigs);
                return;
            }
            if (kept.Count > 0) _deviceComponents[deviceKey] = kept;
            else _deviceComponents.Remove(deviceKey);
        }

        var current = components.Where(component => component.Config is not null)
            .Select(ComponentIdentity)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var gone in previous.Where(old => !current.Contains(ComponentIdentity(old))))
            await ProcessDiscoveryMessageAsync(gone.Platform, deviceKey, gone.Id, string.Empty, cancellationToken, retained);
        foreach (var component in components.Where(component => component.Config is not null))
            await ProcessDiscoveryMessageAsync(component.Platform, deviceKey, component.Id, component.Config!, cancellationToken, retained);
    }

    /// <summary>
    /// The most device-discovery configs an instance remembers. Only each config's component platforms and ids are
    /// kept, which is all that is needed to tell which components a later config of the device dropped.
    /// </summary>
    internal const int MaxDeviceConfigs = 4096;

    private static string ComponentIdentity(HaDeviceComponent component) => $"{component.Platform}\n{component.Id}";

    private async Task ProcessStateMessageAsync(
        IReadOnlyList<HaDeviceRegistry.StateSubscriptionEntry> entries, string payload, DateTimeOffset receivedAtUtc, bool retained,
        CancellationToken cancellationToken)
    {
        foreach (var device in entries.GroupBy(e => e.DeviceSourceId, StringComparer.OrdinalIgnoreCase))
        {
            var stateCache = _deviceStateCache.GetOrAdd(device.Key, _ => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
            var reportedStateKeys = retained ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string? stateJson = null;
            lock (stateCache)
            {
                var applied = false;
                foreach (var entry in device)
                    applied |= HaStateIngest.Apply(entry, payload, stateCache, reportedStateKeys);
                if (applied)
                    stateJson = BuildStateJsonLocked(stateCache);
            }

            if (stateJson is not null)
            {
                await ProcessDeviceStateAsync(
                    device.Key, stateJson, receivedAtUtc, reportedStateKeys ?? HaReportedKeys.None, cancellationToken);
            }
        }
    }

    private async Task ProcessDeviceStateAsync(
        string deviceSourceId, string stateJson, DateTimeOffset receivedAtUtc, IReadOnlySet<string> reportedStateKeys,
        CancellationToken cancellationToken)
    {
        if (_registry.TryGetDiscoveredDevice(deviceSourceId, out var discovered) && discovered is not null)
        {
            var canonical = HaMqttStateParser.Parse(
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
                await _hostServices.DeviceEvents.DeviceStateChangedAsync(deviceSourceId, canonical, stateJson, cancellationToken);
                return;
            }
        }

        await _hostServices.DeviceEvents.DeviceStateChangedAsync(deviceSourceId, stateJson, cancellationToken);
    }

    internal async Task ProcessDiscoveryMessageAsync(string componentType, string nodeId, string objectId, string payload, CancellationToken cancellationToken, bool retained = false, bool publish = true, bool fromRetainedFlush = false)
    {
        if (_stopped) return;
        if (string.IsNullOrWhiteSpace(payload) || payload.Trim() == "{}" || payload.Trim() == "null")
        {
            var removal = _registry.RemoveComponent(componentType, nodeId, objectId);
            var removedDeviceId = removal.RemovedDeviceSourceId ?? removal.UpdatedDevice?.SourceId;
            if (removal.RemovedDeviceSourceId is { } gone) _awaitingSave.TryRemove(gone, out _);
            lock (_retainedConfigsLock)
            {
                var queuedDeviceIds = removedDeviceId is not null
                    ? new[] { removedDeviceId }
                    : _retainedConfigs.Where(pair => pair.Value.Any(item => Matches(item, componentType, nodeId, objectId))).Select(pair => pair.Key).ToArray();
                foreach (var deviceId in queuedDeviceIds)
                {
                    _retainedRemovalTombstones.Add(RetainedComponentKey(deviceId, componentType, nodeId, objectId));
                    RemoveQueuedComponent(deviceId, componentType, nodeId, objectId);
                }
            }
            if (removal.WasRemoved)
            {
                await UnsubscribeDroppedTopicsAsync(cancellationToken);
                if (removal.RemovedDeviceSourceId != null)
                {
                    LogComponentRemovedWithDevice(_logger, _instanceId, componentType, objectId, removal.RemovedDeviceSourceId);
                    _deviceStateCache.TryRemove(removal.RemovedDeviceSourceId, out _);
                    await _hostServices.DeviceEvents.DeviceRemovedAsync(removal.RemovedDeviceSourceId, cancellationToken);
                }
                else if (removal.UpdatedDevice != null)
                {
                    LogComponentRemovedDeviceUpdated(_logger, _instanceId, componentType, objectId, removal.UpdatedDevice.SourceId);
                    await _hostServices.DeviceEvents.DeviceDiscoveredAsync(removal.UpdatedDevice, cancellationToken);
                }
            }
            return;
        }

        var component = HaComponentConfig.Parse(componentType, nodeId, objectId, payload, _commandTopics);
        if (component is null)
        {
            _logger.LogWarning("[HaDiscovery:{Id}] Failed to parse discovery config for {ComponentType}/{NodeId}/{ObjectId}.",
                _instanceId, HaLogText.Safe(componentType), HaLogText.Safe(nodeId), HaLogText.Safe(objectId));
            return;
        }
        if (component.ComponentType == "light" && string.Equals(component.Schema, "template", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("[HaDiscovery:{Id}] Skipped light {NodeId}/{ObjectId}: the template light schema is not supported.",
                _instanceId, HaLogText.Safe(nodeId), HaLogText.Safe(objectId));
            return;
        }

        LogComponentDiscovered(_logger, _instanceId, componentType, component.DeviceSourceId, component.Name);

        lock (_retainedConfigsLock)
        {
            var deviceId = component.DeviceSourceId!;
            var componentKey = RetainedComponentKey(deviceId, componentType, nodeId, objectId);
            if (fromRetainedFlush && _retainedRemovalTombstones.Contains(componentKey)) return;
            _retainedRemovalTombstones.Remove(componentKey);
            var phase = _retainedDevicePhases.GetValueOrDefault(deviceId, RetainedDevicePhase.Live);
            if (!fromRetainedFlush && (retained || phase != RetainedDevicePhase.Live))
            {
                var existing = _retainedConfigs.GetValueOrDefault(deviceId);
                var old = existing?.FindIndex(item => Matches(item, componentType, nodeId, objectId)) ?? -1;
                if (old < 0 && !HasRetainedRoomLocked(componentType, nodeId, objectId)) return;
                if (existing is null)
                    _retainedConfigs[deviceId] = existing = [];
                var buffered = existing;
                if (!_retainedBurstDevices.TryGetValue(deviceId, out var burst))
                    _retainedBurstDevices[deviceId] = burst = new RetainedBurst(_timeProvider.GetUtcNow() + _retainedSettleMaximum);
                _retainedDevicePhases[deviceId] = phase == RetainedDevicePhase.Flushing
                    ? RetainedDevicePhase.Flushing : RetainedDevicePhase.Buffering;
                var value = (componentType, nodeId, objectId, payload);
                if (old >= 0) buffered[old] = value;
                else
                {
                    buffered.Add(value);
                    _retainedConfigCount++;
                }
                burst.Unflushed = true;
                if (phase != RetainedDevicePhase.Flushing)
                {
                    _retainedLastBuffered = _timeProvider.GetUtcNow();
                    ScheduleRetainedSettleLocked();
                }
                return;
            }
        }
        var beforeMap = _channelNumbers.Serialize();
        var result = _registry.AddOrUpdate(component);
        if (result is null)
        {
            _logger.LogWarning("[HaDiscovery:{Id}] Ignored {ComponentType}/{ObjectId} of {DeviceId}: a device may have at most {PerDevice} components and an instance at most {Total}.",
                _instanceId, HaLogText.Safe(componentType), HaLogText.Safe(objectId), HaLogText.Safe(component.DeviceSourceId),
                HaDeviceRegistry.MaxComponentsPerDevice, HaDeviceRegistry.MaxComponents);
            return;
        }
        foreach (var refusedTopic in result.RefusedTopics ?? [])
        {
            _logger.LogWarning("[HaDiscovery:{Id}] {ComponentType}/{ObjectId} of {DeviceId}: the topic {Topic} is not subscribed to, because it holds an MQTT wildcard, starts with $ or is a discovery config topic.",
                _instanceId, HaLogText.Safe(componentType), HaLogText.Safe(objectId), HaLogText.Safe(result.DeviceSourceId), HaLogText.Safe(refusedTopic));
        }
        foreach (var refused in component.RefusedCommandTopics)
            RecordRefusedCommandTopic(componentType, objectId, result.DeviceSourceId, refused);
        foreach (var refused in result.RefusedTemplates)
        {
            _logger.LogWarning("[HaDiscovery:{Id}] {ComponentType}/{ObjectId} of {DeviceId}: the template {Template} is not supported, so the value it covers is not read or sent.",
                _instanceId, HaLogText.Safe(componentType), HaLogText.Safe(objectId), HaLogText.Safe(result.DeviceSourceId), HaLogText.Safe(refused));
        }

        foreach (var newTopic in result.NewTopics)
        {
            _deviceTopics.TryAdd(newTopic, 0);
        }

        if (result.NewTopics.Count > 0 && _connection is { } connection)
        {
            foreach (var newTopic in result.NewTopics)
            {
                await SubscribeDeviceTopicAsync(connection, newTopic, cancellationToken);
            }
        }

        await UnsubscribeDroppedTopicsAsync(cancellationToken);

        if (!fromRetainedFlush && !string.Equals(beforeMap, _channelNumbers.Serialize(), StringComparison.Ordinal))
        {
            try
            {
                await PersistChannelNumbersAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "[HaDiscovery:{Id}] Could not save the channel numbers of device {DeviceId}; it is published once they are saved.", _instanceId, component.DeviceSourceId);
                _awaitingSave.TryAdd(component.DeviceSourceId!, 0);
                HoldUntilChannelNumbersSaved(component.DeviceSourceId!, (componentType, nodeId, objectId, payload));
                return;
            }
        }

        if (publish) await _hostServices.DeviceEvents.DeviceDiscoveredAsync(result.DiscoveredDevice, cancellationToken);
    }

    private void RecordRefusedCommandTopic(string componentType, string objectId, string deviceSourceId, HaRefusedCommandTopic refused)
    {
        _logger.LogWarning("[HaDiscovery:{Id}] {ComponentType}/{ObjectId} of {DeviceId}: the {Key} {Topic} is not used, because {Reason}; the command it carries is not offered.",
            _instanceId, HaLogText.Safe(componentType), HaLogText.Safe(objectId), HaLogText.Safe(deviceSourceId),
            refused.Key, HaLogText.Safe(refused.Topic), refused.Reason);
        var entry = $"{HaLogText.Safe(deviceSourceId)} {HaLogText.Safe(componentType)}/{HaLogText.Safe(objectId)} {refused.Key} {HaLogText.Safe(refused.Topic)}: {refused.Reason}";
        lock (_refusedCommandTopicsLock)
        {
            _refusedCommandTopicCount++;
            _recentRefusedCommandTopics.Remove(entry);
            _recentRefusedCommandTopics.Add(entry);
            if (_recentRefusedCommandTopics.Count > MaxRecentRefusedCommandTopics)
                _recentRefusedCommandTopics.RemoveAt(0);
        }
    }

    /// <summary>
    /// The last check before a publish: every route was built from topics the policy allowed, so this refuses only if
    /// that ever stops holding. Nothing is published when one topic is refused.
    /// </summary>
    internal void EnsureCommandTopicsAllowed(string deviceSourceId, IEnumerable<string> topics)
    {
        if (_commandTopics is null)
            throw new InvalidOperationException("The instance is not configured, so no command is published.");
        foreach (var topic in topics)
        {
            if (_commandTopics.IsAllowed(topic, out var reason))
                continue;
            _logger.LogWarning("[HaDiscovery:{Id}] Refused a command for {DeviceId} to {Topic}, because {Reason}; nothing was published.",
                _instanceId, HaLogText.Safe(deviceSourceId), HaLogText.Safe(topic), reason);
            throw new NotSupportedException(
                $"The command topic {HaLogText.Safe(topic)} of HA device '{HaLogText.Safe(deviceSourceId)}' is not used, because {reason}; nothing was published.");
        }
    }

    private void HoldUntilChannelNumbersSaved(string deviceId, (string Type, string Node, string Object, string Payload) config)
    {
        lock (_retainedConfigsLock)
        {
            var existing = _retainedConfigs.GetValueOrDefault(deviceId);
            var old = existing?.FindIndex(item => Matches(item, config.Type, config.Node, config.Object)) ?? -1;
            if (old < 0 && !HasRetainedRoomLocked(config.Type, config.Node, config.Object)) return;
            if (existing is null)
                _retainedConfigs[deviceId] = existing = [];
            if (old >= 0) existing[old] = config;
            else
            {
                existing.Add(config);
                _retainedConfigCount++;
            }
            if (!_retainedBurstDevices.ContainsKey(deviceId))
                _retainedBurstDevices[deviceId] = new RetainedBurst(_timeProvider.GetUtcNow()) { Settled = true };
            if (_retainedDevicePhases.GetValueOrDefault(deviceId, RetainedDevicePhase.Live) != RetainedDevicePhase.Flushing)
                _retainedDevicePhases[deviceId] = RetainedDevicePhase.Buffering;
        }
        EnsureFlushRetryLoop();
    }

    private void EnsureFlushRetryLoop()
    {
        lock (_retainedConfigsLock)
        {
            if (_stopped || _flushRetryLoop is { IsCompleted: false }) return;
            _flushRetryCts?.Dispose();
            _flushRetryCts = CancellationTokenSource.CreateLinkedTokenSource(_tenureToken);
            _flushRetryLoop = RetryRetainedFlushAsync(_flushRetryCts.Token);
        }
    }

    private async Task RetryRetainedFlushAsync(CancellationToken token)
    {
        await Task.Yield();
        var delay = FirstFlushRetryDelay;
        while (!token.IsCancellationRequested)
        {
            if (FlushRetryLoopDrained()) return;
            try { await Task.Delay(delay, _timeProvider, token); }
            catch (OperationCanceledException) { return; }
            var progressed = await FlushRetainedConfigsAsync(token);
            if (FlushRetryLoopDrained()) return;
            delay = progressed ? FirstFlushRetryDelay : Min(delay * 2, LongestFlushRetryDelay);
        }
    }

    private static readonly TimeSpan FirstFlushRetryDelay = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan LongestFlushRetryDelay = TimeSpan.FromSeconds(30);

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left < right ? left : right;

    private bool FlushRetryLoopDrained()
    {
        lock (_retainedConfigsLock)
        {
            if (_retainedConfigs.Keys.Any(id => _retainedBurstDevices[id].Settled)) return false;
            _flushRetryLoop = null;
            return true;
        }
    }

    private async Task StopFlushRetryAsync()
    {
        CancellationTokenSource? cts;
        Task? flush;
        lock (_retainedConfigsLock)
        {
            cts = _flushRetryCts;
            _flushRetryCts = null;
            flush = _flushRetryLoop;
        }
        if (cts is not null) await cts.CancelAsync();
        if (flush is not null) await AwaitShutdownTaskAsync(flush, "retained flush retry");
        cts?.Dispose();
    }

    private async Task AwaitShutdownTaskAsync(Task task, string taskName)
    {
        try { await task; }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[HaDiscovery:{Id}] {TaskName} failed while stopping.", _instanceId, taskName);
        }
    }

    private async Task SettleRetainedConfigsAsync(CancellationToken token, CancellationToken tenure, long generation)
    {
        try
        {
            while (true)
            {
                DateTimeOffset due;
                lock (_retainedConfigsLock)
                {
                    if (_retainedConfigs.Count == 0) return;
                    due = NextRetainedSettleDueLocked();
                }
                var delay = due - _timeProvider.GetUtcNow();
                if (delay >= ShortestTimerDelay)
                {
                    try { await Task.Delay(delay, _timeProvider, token); }
                    catch (OperationCanceledException) { return; }
                }
                else
                {
                    await Task.Yield();
                }
                bool current;
                lock (_retainedConfigsLock) current = generation == _retainedSettleGeneration;
                if (!current || token.IsCancellationRequested) return;
                await FlushRetainedConfigsAsync(tenure, due);
                lock (_retainedConfigsLock)
                    if (!_retainedConfigs.Keys.Any(id => _retainedBurstDevices[id].Unflushed)) return;
            }
        }
        finally
        {
            lock (_retainedConfigsLock)
            {
                if (generation == _retainedSettleGeneration)
                {
                    _retainedSettleCts?.Dispose();
                    _retainedSettleCts = null;
                }
            }
        }
    }

    private DateTimeOffset NextRetainedSettleDueLocked()
    {
        var due = _retainedLastBuffered + _retainedSettleQuiet;
        foreach (var id in _retainedConfigs.Keys)
            if (_retainedBurstDevices[id] is { Unflushed: true } burst && burst.Deadline < due) due = burst.Deadline;
        return due;
    }

    private string[] TakeSettledRetainedDevicesLocked(DateTimeOffset now)
    {
        var quiet = now >= _retainedLastBuffered + _retainedSettleQuiet;
        var settled = new List<string>();
        foreach (var id in _retainedConfigs.Keys)
        {
            var burst = _retainedBurstDevices[id];
            if (!burst.Settled && (quiet || now >= burst.Deadline)) burst.Settled = true;
            if (!burst.Settled) continue;
            burst.Unflushed = false;
            settled.Add(id);
        }
        return settled.ToArray();
    }

    private void ScheduleRetainedSettleLocked()
    {
        _retainedSettleCts?.Cancel();
        var tenure = _tenureToken;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(tenure);
        _retainedSettleCts = cts;
        var task = SettleRetainedConfigsAsync(cts.Token, tenure, ++_retainedSettleGeneration);
        _retainedSettleTask = task;
        RegisterRetainedSettleTask(task, cts);
    }

    internal void RegisterRetainedSettleTask(Task task, CancellationTokenSource cts)
    {
        lock (_retainedConfigsLock) _retainedSettleTasks.Add(task, cts);
        _ = task.ContinueWith(completed =>
        {
            lock (_retainedConfigsLock) _retainedSettleTasks.Remove(completed);
            cts.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static readonly TimeSpan ShortestTimerDelay = TimeSpan.FromMilliseconds(1);

    private static DateTimeOffset Max(DateTimeOffset left, DateTimeOffset right) => left > right ? left : right;

    private void RemoveQueuedComponent(string deviceId, string type, string node, string obj)
    {
        if (!_retainedConfigs.TryGetValue(deviceId, out var queued)) return;
        ForgetRetainedLocked(queued.RemoveAll(item => item.Type.Equals(type, StringComparison.OrdinalIgnoreCase) &&
            item.Node.Equals(node, StringComparison.OrdinalIgnoreCase) && item.Object.Equals(obj, StringComparison.OrdinalIgnoreCase)));
        if (queued.Count > 0) return;
        _retainedConfigs.Remove(deviceId);
        if (_retainedDevicePhases.GetValueOrDefault(deviceId, RetainedDevicePhase.Live) != RetainedDevicePhase.Buffering) return;
        _retainedBurstDevices.Remove(deviceId);
        _retainedDevicePhases.Remove(deviceId);
    }

    private bool HasRetainedRoomLocked(string type, string node, string obj)
    {
        if (_retainedConfigCount < MaxRetainedConfigs) return true;
        if (!_retainedOverflowLogged)
        {
            _retainedOverflowLogged = true;
            _logger.LogWarning("[HaDiscovery:{Id}] Dropped discovery config {ComponentType}/{NodeId}/{ObjectId}: at most {Limit} configs are buffered while retained configs settle.",
                _instanceId, HaLogText.Safe(type), HaLogText.Safe(node), HaLogText.Safe(obj), MaxRetainedConfigs);
        }
        return false;
    }

    private void ForgetRetainedLocked(int removed)
    {
        _retainedConfigCount -= removed;
        if (_retainedConfigCount == 0) _retainedOverflowLogged = false;
    }

    internal int RetainedConfigCount
    {
        get
        {
            lock (_retainedConfigsLock) return _retainedConfigCount;
        }
    }

    internal int RetainedConfigsActuallyBuffered
    {
        get
        {
            lock (_retainedConfigsLock) return _retainedConfigs.Values.Sum(list => list.Count);
        }
    }

    private static bool Matches((string Type, string Node, string Object, string Payload) item, string type, string node, string obj) =>
        item.Type.Equals(type, StringComparison.OrdinalIgnoreCase) && item.Node.Equals(node, StringComparison.OrdinalIgnoreCase) &&
        item.Object.Equals(obj, StringComparison.OrdinalIgnoreCase);

    private static string RetainedComponentKey(string deviceId, string type, string node, string obj) =>
        $"{deviceId}\u001f{type}\u001f{node}\u001f{obj}";

    private async Task<bool> FlushRetainedConfigsAsync(CancellationToken cancellationToken, DateTimeOffset settledAsOf = default)
    {
        await _retainedFlushLock.WaitAsync(cancellationToken);
        try { return await FlushRetainedConfigsCoreAsync(cancellationToken, settledAsOf); }
        finally { _retainedFlushLock.Release(); }
    }

    private async Task<bool> FlushRetainedConfigsCoreAsync(CancellationToken cancellationToken, DateTimeOffset settledAsOf)
    {
        string[] deviceIds;
        var progressed = false;
        lock (_retainedConfigsLock)
        {
            deviceIds = TakeSettledRetainedDevicesLocked(Max(_timeProvider.GetUtcNow(), settledAsOf));
            if (deviceIds.Length == 0) return false;
            foreach (var id in deviceIds) _retainedDevicePhases[id] = RetainedDevicePhase.Flushing;
        }
        var retryFailureLogged = false;
        foreach (var deviceId in deviceIds)
        {
            var completed = false;
            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    List<(string Type, string Node, string Object, string Payload)> configs;
                    lock (_retainedConfigsLock)
                    {
                        if (!_retainedConfigs.TryGetValue(deviceId, out var buffered) || buffered.Count == 0) break;
                        configs = buffered.ToList();
                    }
                var mapBeforeFlush = _channelNumbers.Serialize();
                _channelNumbers.AssignInitialSorted(deviceId, configs
                        .Where(x => x.Type.Equals("switch", StringComparison.OrdinalIgnoreCase))
                        .Select(x => (x.Object, HaDeviceRegistry.ChannelIdentity(HaComponentConfig.Parse(x.Type, x.Node, x.Object, x.Payload)!))));
                TypedDiscoveredDevice? latest = null;
                var configSnapshot = configs.ToArray();
                foreach (var item in configSnapshot)
                {
                    await ProcessDiscoveryMessageAsync(item.Type, item.Node, item.Object, item.Payload, cancellationToken, publish: false, fromRetainedFlush: true);
                    if (_registry.TryGetDiscoveredDevice(deviceId, out var found)) latest = found;
                }
                    lock (_retainedConfigsLock)
                        if (_retainedConfigs.TryGetValue(deviceId, out var queued) && queued.Any(item => !configSnapshot.Contains(item)))
                            continue;
                if (_awaitingSave.ContainsKey(deviceId) || !string.Equals(mapBeforeFlush, _channelNumbers.Serialize(), StringComparison.Ordinal))
                {
                    try { await PersistChannelNumbersAsync(cancellationToken); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _awaitingSave.TryAdd(deviceId, 0);
                        throw;
                    }
                    _awaitingSave.TryRemove(deviceId, out _);
                }
                if (latest is not null)
                    await _hostServices.DeviceEvents.DeviceDiscoveredAsync(latest, cancellationToken);
                completed = true;
                lock (_retainedConfigsLock)
                {
                    if (_retainedConfigs.TryGetValue(deviceId, out var buffered))
                    {
                        foreach (var item in configSnapshot)
                        {
                            if (buffered.Remove(item)) ForgetRetainedLocked(1);
                        }
                        if (buffered.Count == 0) _retainedConfigs.Remove(deviceId);
                    }
                    if (_retainedConfigs.ContainsKey(deviceId)) { completed = false; continue; }
                }
                break;
                }
                lock (_retainedConfigsLock)
                {
                    if (!_retainedConfigs.ContainsKey(deviceId)) completed = true;
                }
            }
            catch (OperationCanceledException)
            {
                lock (_retainedConfigsLock) _retainedDevicePhases[deviceId] = RetainedDevicePhase.Buffering;
                if (cancellationToken.IsCancellationRequested) throw;
                EnsureFlushRetryLoop();
            }
            catch (Exception ex)
            {
                if (!retryFailureLogged)
                {
                    _logger.LogError(ex, "[HaDiscovery:{Id}] Failed to flush retained discovery for device {DeviceId}; keeping it buffered.", _instanceId, deviceId);
                    retryFailureLogged = true;
                }
                lock (_retainedConfigsLock)
                {
                    if (!_retainedConfigs.TryGetValue(deviceId, out var retry)) { completed = true; }
                    _retainedDevicePhases[deviceId] = RetainedDevicePhase.Buffering;
                }
                if (!completed) EnsureFlushRetryLoop();
            }
            finally
            {
                if (completed)
                    lock (_retainedConfigsLock)
                    {
                        if (!_retainedConfigs.ContainsKey(deviceId))
                        {
                            _retainedBurstDevices.Remove(deviceId);
                            _retainedDevicePhases[deviceId] = RetainedDevicePhase.Live;
                            progressed = true;
                        }
                        else
                        {
                            _retainedDevicePhases[deviceId] = RetainedDevicePhase.Buffering;
                            ScheduleRetainedSettleLocked();
                        }
                    }
                else
                {
                    lock (_retainedConfigsLock)
                    {
                        if (!_retainedConfigs.TryGetValue(deviceId, out var queued) || queued.Count == 0)
                        {
                            _retainedConfigs.Remove(deviceId);
                            _retainedBurstDevices.Remove(deviceId);
                            _retainedDevicePhases[deviceId] = RetainedDevicePhase.Live;
                        }
                        else
                        {
                            _retainedDevicePhases[deviceId] = RetainedDevicePhase.Buffering;
                        }
                    }
                }
            }
        }
        return progressed;
    }

    private bool IsDiscoveryTopic(string topic, out string componentType, out string nodeId, out string objectId)
    {
        componentType = string.Empty;
        nodeId = string.Empty;
        objectId = string.Empty;

        var prefix = _discoveryPrefix;
        if (!topic.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
            return false;

        var rest = topic[(prefix.Length + 1)..];
        var segments = rest.Split('/');

        if (segments.Length == 3 && string.Equals(segments[2], "config", StringComparison.OrdinalIgnoreCase))
        {
            componentType = segments[0];
            nodeId = string.Empty;
            objectId = segments[1];
            return true;
        }

        if (segments.Length == 4 && string.Equals(segments[3], "config", StringComparison.OrdinalIgnoreCase))
        {
            componentType = segments[0];
            nodeId = segments[1];
            objectId = segments[2];
            return true;
        }

        return false;
    }

    private static string BuildMqttPayload(JsonElement value, HaCommandRoute route)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.True:
                return route.PayloadOn ?? "ON";
            case JsonValueKind.False:
                return route.PayloadOff ?? "OFF";
            case JsonValueKind.String:
            {
                var str = value.GetString()!;
                if (string.Equals(str, "ON", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(str, "true", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(str, "1", StringComparison.OrdinalIgnoreCase))
                    return route.PayloadOn ?? "ON";
                if (string.Equals(str, "OFF", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(str, "false", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(str, "0", StringComparison.OrdinalIgnoreCase))
                    return route.PayloadOff ?? "OFF";
                return str;
            }
            default:
                return value.GetRawText();
        }
    }

    private static string BuildStateJsonLocked(Dictionary<string, string> state)
    {
        using var ms = new MemoryStream();
        using var writer = new Utf8JsonWriter(ms);
        writer.WriteStartObject();

        foreach (var (key, rawValue) in state)
        {
            writer.WritePropertyName(key);
            try
            {
                using var doc = JsonDocument.Parse(rawValue);
                doc.RootElement.WriteTo(writer);
            }
            catch (Exception)
            {
                writer.WriteStringValue(rawValue);
            }
        }

        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct)
    {
        var data = new Dictionary<string, object?>
        {
            ["topicsSubscribed"] = _registry.TopicsSubscribed,
            ["configsParsed"] = _registry.ConfigsParsed,
            ["allowedCommandTopics"] = _commandTopics?.Patterns ?? [],
        };
        lock (_refusedCommandTopicsLock)
        {
            data["refusedCommandTopicCount"] = _refusedCommandTopicCount;
            data["recentRefusedCommandTopics"] = _recentRefusedCommandTopics.ToArray();
        }

        return Task.FromResult<IReadOnlyDictionary<string, object?>>(data);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[HaDiscovery:{Id}] No saved channel-number map; initializing channel numbers from discovery.")]
    private static partial void LogNoSavedChannelMap(ILogger logger, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[HaDiscovery:{Id}] Saved channel-number map is corrupt; initializing a new map.")]
    private static partial void LogCorruptChannelMap(ILogger logger, Guid id);

    [LoggerMessage(Level = LogLevel.Information, Message = "[HaDiscovery:{Id}] Resync triggered — re-publishing discovery birth.")]
    private static partial void LogResyncTriggered(ILogger logger, Guid id);

    [LoggerMessage(Level = LogLevel.Information, Message = "[HaDiscovery:{Id}] This replica holds the MQTT ingest lease and connects to {Host}:{Port}.")]
    private static partial void LogHoldsIngestLease(ILogger logger, Guid id, string host, int port);

    [LoggerMessage(Message = "[HaDiscovery:{Id}] The MQTT ingest lease probe failed; treating the lease as lost.")]
    private static partial void LogLeaseProbeFailed(ILogger logger, LogLevel level, Exception exception, Guid id);

    [LoggerMessage(Message = "[HaDiscovery:{Id}] The MQTT ingest lease was lost; this replica closes its broker connection.")]
    private static partial void LogLeaseLostNotice(ILogger logger, LogLevel level, Guid id);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[HaDiscovery:{Id}] Subscribed to {Kind} topic {Topic}.")]
    private static partial void LogTopicSubscribed(ILogger logger, Guid id, string kind, string topic);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[HaDiscovery:{Id}] Availability payload on {Topic} matches neither available nor not-available; ignored.")]
    private static partial void LogAvailabilityPayloadIgnored(ILogger logger, Guid id, string topic);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[HaDiscovery:{Id}] Removed HA component {ComponentType}/{ObjectId}. Full device removed: {DeviceId}.")]
    private static partial void LogComponentRemovedWithDevice(ILogger logger, Guid id, string componentType, string objectId, string deviceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[HaDiscovery:{Id}] Removed HA component {ComponentType}/{ObjectId}. Device updated: {DeviceId}.")]
    private static partial void LogComponentRemovedDeviceUpdated(ILogger logger, Guid id, string componentType, string objectId, string deviceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[HaDiscovery:{Id}] Discovered HA component {ComponentType} for device {DeviceId} ({Name}).")]
    private static partial void LogComponentDiscovered(ILogger logger, Guid id, string componentType, string? deviceId, string? name);
}
