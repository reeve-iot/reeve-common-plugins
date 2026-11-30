using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;
using Reeve.Plugins.HaMqttDiscovery;
using Xunit;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class WireFormatGoldenTests
{
    [Fact]
    public void Channel_map_serializes_to_the_golden_bytes()
    {
        var map = HaChannelNumberMap.Deserialize(MapGolden);

        map.Serialize().Should().Be(MapGolden);
    }

    [Fact]
    public async Task Settings_store_row_matches_the_golden_bytes_and_loads_back()
    {
        var instanceId = Guid.NewGuid();
        var store = new HostModelStore();
        TypedDiscoveredDevice? latest = null;
        var host = Host(store, device => latest = device);

        var first = new HaMqttDiscoveryPlugin(instanceId, LoneReplica.Config(), host);
        await LoneReplica.StartAsync(first);
        await first.ProcessDiscoveryMessageAsync("switch", "", "relay_b", Config("zażółć"), default);
        await first.ProcessDiscoveryMessageAsync("switch", "", "relay_a", Config("a<b"), default);
        await first.StopAsync(default);
        var numbers = Numbers(latest!);

        store.Row.Should().Be(StoredRowGolden);

        var restarted = new HaMqttDiscoveryPlugin(instanceId, LoneReplica.Config(), host);
        await LoneReplica.StartAsync(restarted);
        await restarted.ProcessDiscoveryMessageAsync("switch", "", "relay_a", Config("a<b"), default);
        await restarted.ProcessDiscoveryMessageAsync("switch", "", "relay_b", Config("zażółć"), default);
        await restarted.StopAsync(default);

        Numbers(latest!).Should().Equal(numbers);
        store.Row.Should().Be(StoredRowGolden);
    }

    private static Dictionary<string, int> Numbers(TypedDiscoveredDevice device) =>
        ((DiscoveredSwitchDevice)device).Channels.ToDictionary(c => c.SourceId!, c => c.Index);

    private static string Config(string uniqueId) => JsonSerializer.Serialize(new
    {
        unique_id = uniqueId, state_topic = $"device/{uniqueId}/state", command_topic = $"device/{uniqueId}/set",
        device = new { identifiers = new[] { "golden-device" }, name = "Relay" }
    });

    private static IPluginHostServices Host(HostModelStore store, Action<TypedDiscoveredDevice> discovered)
    {
        var sink = Substitute.For<IDeviceEventSink>();
        sink.When(s => s.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()))
            .Do(call => discovered((TypedDiscoveredDevice)call[0]));
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<Reeve.PluginAbstractions.Cluster.IPluginConnectionOwnership>().Returns(LoneReplica.Granting());
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(sink);
        host.TryGet<ISettingsStoreAccess>().Returns(store);
        var mqtt = Substitute.For<IMqttEgress>();
        var connection = Substitute.For<IMqttConnection>();
        connection.IsConnected.Returns(true);
        mqtt.CreateMqttConnection(Arg.Any<MqttConnectionOptions>()).Returns(connection);
        host.TryGet<IMqttEgress>().Returns(mqtt);
        return host;
    }

    private sealed class HostModelStore : ISettingsStoreAccess, IIntegrationSettingsStore
    {
        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

        public string? Row { get; private set; }

        public Task WithSettingsStoreAsync(Func<IIntegrationSettingsStore, CancellationToken, Task> action, CancellationToken ct) => action(this, ct);
        public Task<T> WithSettingsStoreAsync<T>(Func<IIntegrationSettingsStore, CancellationToken, Task<T>> action, CancellationToken ct) => action(this, ct);
        public Task<IReadOnlyDictionary<string, string>> GetInstanceConfigAsync(Guid id, CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<string, string>>(LoneReplica.Config());
        public Task SaveInstanceConfigAsync(Guid id, IReadOnlyDictionary<string, string> config, IEnumerable<string>? secrets, DateTimeOffset updatedAt, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteInstanceConfigAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;

        public Task SaveValueAsync<TValue>(string integrationKey, string settingKey, TValue value, DateTimeOffset updatedAt, CancellationToken ct)
        {
            Row = JsonSerializer.Serialize(value, Web);
            return Task.CompletedTask;
        }

        public Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey, CancellationToken ct) =>
            Task.FromResult(Row is null ? default : JsonSerializer.Deserialize<TValue>(Row, Web));
    }

    private const string MapGolden = @"{""golden-device"":{""za\u017C\u00F3\u0142\u0107"":1,""a\u003Cb"":2}}";
    private const string StoredRowGolden = @"""{\u0022golden-device\u0022:{\u0022za\\u017C\\u00F3\\u0142\\u0107\u0022:1,\u0022a\\u003Cb\u0022:2}}""";
}
