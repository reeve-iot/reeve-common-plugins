using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.Plugins.Shared.Mqtt;

namespace Reeve.Plugins.HaMqttDiscovery;

public sealed class HaMqttDiscoveryPlugin : IInputPlugin, IPluginDiagnostics
{
    private readonly Guid _instanceId;
    private readonly HaMqttDiscoverySettings _settings;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private readonly HaChannelNumberStore _channelNumbers;
    private readonly HaIngestState _ingest;
    private readonly MqttDeviceAvailability _availability;
    private readonly HaBrokerLink _link;
    private readonly HaIngestLease _lease;
    private readonly HaRetainedConfigBuffer _retained;
    private readonly HaComponentIntake _components;
    private readonly HaDeviceConfigIntake _devices;
    private readonly HaTopicRouter _router;
    private readonly HaCommandPublisher _commands;
    private volatile bool _started;
    private bool _disposed;

    public HaMqttDiscoveryPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
        : this(instanceId, config, hostServices, TimeProvider.System) { }

    internal HaMqttDiscoveryPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices, TimeProvider timeProvider)
    {
        _instanceId = instanceId;
        _logger = hostServices.Logger;
        _settings = HaMqttDiscoverySettings.Read(config);
        _channelNumbers = new HaChannelNumberStore(instanceId, hostServices.TryGet<ISettingsStoreAccess>(), _logger);
        _ingest = new HaIngestState(_channelNumbers.Numbers, _settings.DiscoveryPrefix);
        _availability = new MqttDeviceAvailability(instanceId, hostServices,
            () => _ingest.Registry.GetDiscoveredDeviceIds(), deviceId => _ingest.Registry.FollowsAvailability(deviceId));
        _link = new HaBrokerLink(instanceId, _settings, hostServices, _logger, _availability, ProcessMessageAsync);
        _lease = new HaIngestLease(instanceId, _settings, hostServices.TryGet<IPluginConnectionOwnership>(), _logger,
            OpenConnectionAsync, CloseConnectionAsync);
        _retained = new HaRetainedConfigBuffer(instanceId, _logger, timeProvider, _settings, _ingest,
            (deviceId, configs, ct) => _components!.ApplyRetainedAsync(deviceId, configs, ct),
            (deviceId, ct) => _components!.PublishRetainedAsync(deviceId, ct));
        _components = new HaComponentIntake(instanceId, _settings.CommandTopics, hostServices, _ingest, _channelNumbers, _link, _retained, _availability);
        _devices = new HaDeviceConfigIntake(instanceId, _logger, _ingest, _components);
        _router = new HaTopicRouter(instanceId, _settings.DiscoveryPrefix, _logger, _ingest,
            new HaStateReporter(instanceId, hostServices, _ingest, _availability, _logger), _devices, _components);
        _commands = new HaCommandPublisher(instanceId, _settings.CommandTopics, _ingest, _link, _logger);
    }

    internal TimeSpan OwnershipInterval
    {
        get => _lease.OwnershipInterval;
        init => _lease.OwnershipInterval = value;
    }

    internal TimeSpan LeaseProbeInterval
    {
        get => _lease.LeaseProbeInterval;
        init => _lease.LeaseProbeInterval = value;
    }

    internal bool Ingesting => _link.Connection is not null;

    internal int RetainedConfigCount => _retained.Count;

    internal int RetainedConfigsActuallyBuffered => _retained.ActuallyBuffered;

    public bool SupportsRedescribe => true;

    public bool SupportsTypedCommands => true;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _startLock.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) return;

            if (_settings.Problem is not null)
            {
                _logger.LogWarning("[HaDiscovery:{Id}] This instance is not configured: {Problem}", _instanceId, _settings.Problem);
                return;
            }

            if (!_channelNumbers.IsPersistent)
                _logger.LogWarning("[HaDiscovery:{Id}] Settings store is unavailable; channel numbers will not survive restart.", _instanceId);
            _ingest.Stopped = false;

            if (_lease.IsShared)
                _lease.Start();
            else
                await OpenConnectionAsync(cancellationToken);

            _started = true;
        }
        finally
        {
            _startLock.Release();
        }
    }

    public async ValueTask<RedescribeResult> RedescribeDeviceAsync(string sourceId, RedescribeOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (options.Interview)
            return new RedescribeResult.NotSupported("Home Assistant MQTT discovery does not support interviews.");
        if (_lease.IsFollower)
            return new RedescribeResult.NotOwner();
        if (_ingest.Registry.ConfigsParsed == 0)
            return new RedescribeResult.NotSupported("HA MQTT discovery is waiting for retained discovery configs.");
        if (_availability.IsLinkDown)
            return new RedescribeResult.Unreachable("The MQTT broker is not connected.");
        if (_retained.IsSettling(sourceId))
            return new RedescribeResult.NotSupported("HA MQTT discovery is waiting for the retained config burst to settle.");
        if (_ingest.Registry.TryGetDiscoveredDevice(sourceId, out var device) && device is not null)
            return new RedescribeResult.Described([device]);
        return new RedescribeResult.Unreachable($"No Home Assistant discovery config is known for '{sourceId}'.");
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _startLock.WaitAsync(cancellationToken);
        try
        {
            if (!_disposed) await StopCoreAsync();
        }
        finally
        {
            _startLock.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        _started = false;
        _ingest.Stopped = true;
        await _lease.StopAsync();
        await CloseConnectionAsync();
    }

    public Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (_lease.IsFollower)
            return _lease.TriggerResyncOnHolderAsync(cancellationToken);
        return _link.RepublishBirthAsync(_link.Connection, cancellationToken);
    }

    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
    {
        if (!_lease.IsFollower)
            return _commands.PublishRawAsync(_link.Connection, deviceSourceId, payloadJson, cancellationToken);
        HaCommandPublisher.EnsureRawPayloadReadable(deviceSourceId, payloadJson);
        return _lease.SendDeviceCommandToHolderAsync(deviceSourceId, commandName, payloadJson, cancellationToken);
    }

    public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (_lease.IsFollower)
            return _lease.SendDeviceCommandToHolderAsync(deviceSourceId, command, cancellationToken);
        return _commands.PublishTypedAsync(_link.Connection, deviceSourceId, command, cancellationToken);
    }

    internal void EnsureCommandTopicsAllowed(string deviceSourceId, IEnumerable<string> topics) =>
        _commands.EnsureCommandTopicsAllowed(deviceSourceId, topics);

    public PluginHealthReport GetHealth()
    {
        var now = DateTimeOffset.UtcNow;
        if (_settings.Problem is not null)
        {
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, _settings.Problem, now);
        }

        if (!_started)
        {
            return new PluginHealthReport(PluginHealthStatus.Unknown, "Not started.", now);
        }

        if (_lease.IsFollower)
        {
            return _lease.StandbyHealth
                ?? new PluginHealthReport(PluginHealthStatus.Unknown, "Waiting for the ingest lease.", now);
        }

        if (MqttHealth.Problem(_link.Connection, _settings.Host, _settings.Port, _settings.UseMqtt5) is { } problem)
            return new PluginHealthReport(PluginHealthStatus.Degraded, problem, now);

        var renumbered = _channelNumbers.RenumberedCount;
        if (renumbered > 0)
            return new PluginHealthReport(PluginHealthStatus.Degraded, $"{renumbered} device(s) were renumbered by another writer of the channel map and are left out; restart the instance to rebuild them from the saved numbers.", now);

        var held = _channelNumbers.AwaitingSaveCount;
        return held > 0
            ? new PluginHealthReport(PluginHealthStatus.Degraded, $"{held} device(s) wait for their channel numbers to be saved; they are published once the save succeeds.", now)
            : new PluginHealthReport(PluginHealthStatus.Healthy, $"Connected to {_settings.Host}:{_settings.Port}.", now);
    }

    public async ValueTask DisposeAsync()
    {
        await _startLock.WaitAsync(CancellationToken.None);
        try
        {
            if (_disposed) return;
            _disposed = true;
            await StopCoreAsync();
            await _retained.EndLifetimeAsync();
            _retained.Dispose();
        }
        finally
        {
            _startLock.Release();
        }
    }

    private async Task OpenConnectionAsync(CancellationToken cancellationToken)
    {
        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            if (_link.Connection is not null) return;

            ForgetIngestedState();
            await _channelNumbers.MergeStoredAsync(cancellationToken);

            var connection = _link.Open();
            _retained.RenewTenure();
            _link.Attach(connection);
            await _link.ConnectAsync(connection, cancellationToken);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private async Task CloseConnectionAsync()
    {
        await _connectionLock.WaitAsync(CancellationToken.None);
        try
        {
            _lease.Released();
            var connection = _link.Detach();

            await _retained.EndTenureAsync();
            await _retained.StopAsync();

            if (connection is not null)
                await _link.CloseAsync(connection);

            ForgetIngestedState();
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private void ForgetIngestedState()
    {
        _retained.Forget();
        _devices.Forget();
        _ingest.DeviceStates.Clear();
        _availability.ForgetAll();
        _channelNumbers.ForgetAwaitingSaves();
        _channelNumbers.ForgetRenumbered();
        _ingest.ResetRegistry();
    }

    internal Task ProcessMessageAsync(string topic, string payload, bool retained, CancellationToken cancellationToken) =>
        _router.RouteAsync(topic, payload, retained, cancellationToken);

    internal Task ProcessDiscoveryMessageAsync(string componentType, string nodeId, string objectId, string payload, CancellationToken cancellationToken) =>
        _components.ProcessAsync(componentType, nodeId, objectId, payload, retained: false, cancellationToken);

    internal sealed class ChannelMapUnreadableException(Exception inner)
        : Exception($"The saved channel-number map could not be read: {inner.Message}", inner);

    internal void RegisterRetainedSettleTask(Task task, CancellationTokenSource cts) => _retained.RegisterSettleTask(task, cts);

    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct)
    {
        var data = new Dictionary<string, object?>
        {
            ["topicsSubscribed"] = _ingest.Registry.TopicsSubscribed,
            ["configsParsed"] = _ingest.Registry.ConfigsParsed,
            ["allowedCommandTopics"] = _settings.CommandTopics?.GetPatterns() ?? [],
        };
        _components.RefusedCommandTopics.CopyTo(data);

        return Task.FromResult<IReadOnlyDictionary<string, object?>>(data);
    }
}
