using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Mqtt;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

internal static class LoneReplica
{
    public static IPluginHostServices Host(
        IDeviceEventSink sink, ISettingsStoreAccess? settings = null, IPluginConnectionOwnership? ownership = null, IMqttEgress? mqtt = null)
    {
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(sink);
        if (settings is not null) host.TryGet<ISettingsStoreAccess>().Returns(settings);
        host.TryGet<IPluginConnectionOwnership>().Returns(ownership ?? new GrantingOwnership());
        if (mqtt is null) UseMqtt(host); else host.TryGet<IMqttEgress>().Returns(mqtt);
        return host;
    }

    public static IPluginConnectionOwnership Granting() => new GrantingOwnership();

    public static Dictionary<string, string> Config() => new() { ["Host"] = "broker.local" };

    public static void UseMqtt(IPluginHostServices host)
    {
        var mqtt = Mqtt();
        host.TryGet<IMqttEgress>().Returns(mqtt);
    }

    private static IMqttEgress Mqtt()
    {
        var mqtt = Substitute.For<IMqttEgress>();
        var connection = Substitute.For<IMqttConnection>();
        connection.IsConnected.Returns(true);
        mqtt.CreateMqttConnection(Arg.Any<MqttConnectionOptions>()).Returns(connection);
        return mqtt;
    }

    public static async Task StartAsync(HaMqttDiscoveryPlugin plugin)
    {
        await plugin.StartAsync(default);
        await WaitAsync(() => plugin.Ingesting);
    }

    public static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(10);
        condition().Should().BeTrue();
    }

    private sealed class GrantingOwnership : IPluginConnectionOwnership
    {
        public bool IsMultiReplica => true;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IPluginConnectionLease?>(new HeldLease(resourceId));
    }

    private sealed class HeldLease(string resourceId) : IPluginConnectionLease
    {
        public string ResourceId => resourceId;

        public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
