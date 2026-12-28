using Reeve.PluginAbstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Shared.Mqtt;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

internal sealed class FakeMqttConnection : IMqttConnection
{
    private int connectCount;
    private int disposeCount;

    public bool IsConnected { get; set; } = true;
    public MqttConnectRefusal ConnectRefusal { get; set; }
    public int RefusedSubscriptions { get; set; }
    public List<MqttOutboundMessage> Published { get; } = new();
    public List<MqttSubscription> Subscriptions { get; } = new();
    public List<string> Unsubscribed { get; } = new();
    public string? RefuseFilter { get; set; }
    public Task PublishCompletion { get; set; } = Task.CompletedTask;
    public Task CloseCompletion { get; set; } = Task.CompletedTask;
    public int ConnectCount => Volatile.Read(ref connectCount);
    public bool Disposed => Volatile.Read(ref disposeCount) > 0;

    public Task ConnectAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref connectCount);
        return Task.CompletedTask;
    }

    public Task PublishAsync(MqttOutboundMessage message, CancellationToken cancellationToken)
    {
        Published.Add(message);
        return PublishCompletion;
    }

    public Task SubscribeAsync(MqttSubscription subscription, CancellationToken cancellationToken)
    {
        if (subscription.TopicFilter == RefuseFilter)
        {
            RefuseFilter = null;
            throw new InvalidOperationException("refused");
        }
        Subscriptions.Add(subscription);
        return Task.CompletedTask;
    }

    public Task UnsubscribeAsync(string topicFilter, CancellationToken cancellationToken)
    {
        Unsubscribed.Add(topicFilter);
        Subscriptions.RemoveAll(subscription => subscription.TopicFilter == topicFilter);
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref disposeCount);
        IsConnected = false;
        return new ValueTask(CloseCompletion);
    }

    public async Task DeliverAsync(string topic, string payload, bool retain = false)
    {
        var inbound = new MqttInboundMessage(topic, payload) { Retain = retain };
        foreach (var sub in Subscriptions.Where(s => TopicMatches(s.TopicFilter, topic)).ToList())
        {
            await sub.Handler(inbound, CancellationToken.None);
        }
    }

    private static bool TopicMatches(string filter, string topic)
    {
        var f = filter.Split('/');
        var t = topic.Split('/');
        for (var i = 0; i < f.Length; i++)
        {
            if (f[i] == "#") return true;
            if (i >= t.Length) return false;
            if (f[i] == "+") continue;
            if (!string.Equals(f[i], t[i], StringComparison.Ordinal)) return false;
        }
        return f.Length == t.Length;
    }
}

internal sealed class FakeMqttBroker : IMqttBroker
{
    private readonly Queue<FakeMqttConnection> prepared = new();
    private readonly List<FakeMqttConnection> created = new();

    public FakeMqttBroker(params FakeMqttConnection[] connections)
    {
        foreach (var connection in connections) prepared.Enqueue(connection);
    }

    public List<MqttConnectionOptions> Options { get; } = new();

    public IReadOnlyList<FakeMqttConnection> Created
    {
        get { lock (created) return created.ToArray(); }
    }

    public Exception? Failure { get; set; }

    public IMqttConnection Open(MqttConnectionOptions options)
    {
        lock (created)
        {
            if (Failure is { } failure) throw failure;
            Options.Add(options);
            var connection = prepared.Count > 0 ? prepared.Dequeue() : new FakeMqttConnection();
            created.Add(connection);
            return connection;
        }
    }
}

internal sealed class FakeIngestOwnership : IPluginConnectionOwnership
{
    private readonly Lock gate = new();
    private readonly List<FakeIngestLease> leases = new();
    private int acquireAttempts;

    public bool Grants { get; set; } = true;
    public Exception? AcquireFailure { get; set; }
    public Exception? ForwardFailure { get; set; }
    public List<string> AcquiredResources { get; } = new();
    public List<(string ResourceId, string DeviceSourceId, DeviceCommand Command)> ForwardedTyped { get; } = new();
    public List<(string ResourceId, string DeviceSourceId, string CommandName, string PayloadJson)> ForwardedRaw { get; } = new();
    public List<string> ForwardedResyncs { get; } = new();

    public bool IsMultiReplica => true;

    public int AcquireAttempts => Volatile.Read(ref acquireAttempts);

    public IReadOnlyList<FakeIngestLease> Leases
    {
        get { lock (gate) return leases.ToArray(); }
    }

    public FakeIngestLease? Current
    {
        get { lock (gate) return leases.LastOrDefault(); }
    }

    public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref acquireAttempts);
        lock (gate)
        {
            if (AcquireFailure is { } failure)
            {
                AcquireFailure = null;
                throw failure;
            }

            if (!Grants)
            {
                return Task.FromResult<IPluginConnectionLease?>(null);
            }

            var lease = new FakeIngestLease(resourceId);
            leases.Add(lease);
            AcquiredResources.Add(resourceId);
            return Task.FromResult<IPluginConnectionLease?>(lease);
        }
    }

    public Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, DeviceCommand command,
        CancellationToken cancellationToken)
    {
        lock (gate) ForwardedTyped.Add((resourceId, deviceSourceId, command));
        return ForwardFailure is { } failure ? Task.FromException(failure) : Task.CompletedTask;
    }

    public Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, string commandName, string payloadJson,
        CancellationToken cancellationToken)
    {
        lock (gate) ForwardedRaw.Add((resourceId, deviceSourceId, commandName, payloadJson));
        return ForwardFailure is { } failure ? Task.FromException(failure) : Task.CompletedTask;
    }

    public Task TriggerResyncOnHolderAsync(string resourceId, CancellationToken cancellationToken)
    {
        lock (gate) ForwardedResyncs.Add(resourceId);
        return ForwardFailure is { } failure ? Task.FromException(failure) : Task.CompletedTask;
    }
}

internal sealed class FakeIngestLease(string resourceId) : IPluginConnectionLease
{
    private readonly CancellationTokenSource lost = new();
    private volatile bool owned = true;
    private volatile bool probeThrows;
    private int disposeCount;

    public string ResourceId => resourceId;

    public CancellationToken Lost => lost.Token;

    public bool Disposed => Volatile.Read(ref disposeCount) > 0;

    public void Lose()
    {
        owned = false;
        lost.Cancel();
    }

    public void SignalLost() => lost.Cancel();

    public void AnswerNotOwned() => owned = false;

    public void FailProbes() => probeThrows = true;

    public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) =>
        probeThrows ? Task.FromException<bool>(new InvalidOperationException("probe failed")) : Task.FromResult(owned);

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref disposeCount);
        return ValueTask.CompletedTask;
    }
}

internal static class Eventually
{
    public static async Task HoldsAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Condition never held: {because}");
            }
            await Task.Delay(5);
        }
    }
}

internal sealed class RecordingLogger : Microsoft.Extensions.Logging.ILogger
{
    private readonly List<string> warnings = [];

    public IReadOnlyList<string> Warnings
    {
        get { lock (warnings) return warnings.ToArray(); }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
        {
            lock (warnings) warnings.Add(formatter(state, exception));
        }
    }
}
