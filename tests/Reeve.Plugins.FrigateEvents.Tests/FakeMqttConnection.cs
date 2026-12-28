using Reeve.Plugins.Shared.Mqtt;

namespace Reeve.Plugins.FrigateEvents.Frigate.Tests;

internal sealed class FakeMqttConnection : IMqttConnection
{
    private readonly Dictionary<string, MqttSubscription> _subscriptions = new(StringComparer.Ordinal);

    public bool IsConnected { get; private set; }

    public MqttConnectRefusal ConnectRefusal { get; set; }

    public int RefusedSubscriptions { get; set; }

    public bool StaysConnectedAfterDispose { get; set; }
    public void Disconnect() => IsConnected = false;
    public List<MqttOutboundMessage> Published { get; } = [];
    public IReadOnlyCollection<string> SubscribedFilters => _subscriptions.Keys;

    public Task ConnectAsync(CancellationToken ct) { IsConnected = true; return Task.CompletedTask; }

    public Exception? PublishFault { get; set; }
    public int RefusedPublishes { get; private set; }

    public Task PublishAsync(MqttOutboundMessage message, CancellationToken ct)
    {
        if (PublishFault is { } fault)
        {
            RefusedPublishes++;
            return Task.FromException(fault);
        }

        Published.Add(message);
        return Task.CompletedTask;
    }

    public Task SubscribeAsync(MqttSubscription subscription, CancellationToken ct)
    { _subscriptions[subscription.TopicFilter] = subscription; return Task.CompletedTask; }

    public Task UnsubscribeAsync(string topicFilter, CancellationToken ct)
    { _subscriptions.Remove(topicFilter); return Task.CompletedTask; }

    public Task DeliverAsync(string topic, string payload, bool retained = false)
        => _subscriptions.FirstOrDefault(entry => Matches(entry.Key, topic)).Value is { } subscription
            ? subscription.Handler(new MqttInboundMessage(topic, payload) { Retain = retained }, CancellationToken.None)
            : Task.CompletedTask;

    private static bool Matches(string filter, string topic)
    {
        var filterLevels = filter.Split('/');
        var topicLevels = topic.Split('/');

        for (var i = 0; i < filterLevels.Length; i++)
        {
            if (filterLevels[i] == "#")
            {
                return true;
            }

            if (i >= topicLevels.Length
                || (filterLevels[i] != "+" && !string.Equals(filterLevels[i], topicLevels[i], StringComparison.Ordinal)))
            {
                return false;
            }
        }

        return filterLevels.Length == topicLevels.Length;
    }

    public ValueTask DisposeAsync()
    {
        IsConnected = StaysConnectedAfterDispose;
        return ValueTask.CompletedTask;
    }
}
