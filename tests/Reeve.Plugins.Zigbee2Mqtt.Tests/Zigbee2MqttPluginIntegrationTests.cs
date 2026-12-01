using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Zigbee2Mqtt;
using Reeve.Plugins.Zigbee2Mqtt.Mqtt;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class Zigbee2MqttBrokerFixture : IAsyncLifetime
{
    public bool IsAvailable { get; private set; }

    public string Host { get; } = Environment.GetEnvironmentVariable("TEST_MQTT_HOST") ?? "localhost";
    public int Port { get; } = int.TryParse(Environment.GetEnvironmentVariable("MQTT_PORT"), out var p) ? p : 1884;
    public string? Username { get; } = Environment.GetEnvironmentVariable("TEST_MQTT_USERNAME") ?? "reeve-test";
    public string? Password { get; } = Environment.GetEnvironmentVariable("TEST_MQTT_PASSWORD") ?? "reeve-test";

    public async ValueTask InitializeAsync()
    {
        IsAvailable = await ProbeBrokerAsync();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<bool> ProbeBrokerAsync()
    {
        try
        {
            var factory = new MqttClientFactory();
            using var client = factory.CreateMqttClient();
            var options = new MqttClientOptionsBuilder()
                .WithTcpServer(Host, Port)
                .WithCredentials(Username, Password)
                .WithTimeout(TimeSpan.FromSeconds(3))
                .Build();
            var result = await client.ConnectAsync(options);
            if (result.ResultCode == MqttClientConnectResultCode.Success)
            {
                await client.DisconnectAsync();
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public async Task PublishAsync(string topic, string payload)
    {
        var factory = new MqttClientFactory();
        using var client = factory.CreateMqttClient();
        await client.ConnectAsync(new MqttClientOptionsBuilder()
            .WithTcpServer(Host, Port)
            .WithCredentials(Username, Password)
            .Build());
        await client.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .Build());
        await client.DisconnectAsync();
    }
}

[Collection("Zigbee2MqttBroker")]
public sealed class Zigbee2MqttPluginIntegrationTests
{
    private readonly Zigbee2MqttBrokerFixture _broker;

    public Zigbee2MqttPluginIntegrationTests(Zigbee2MqttBrokerFixture broker)
    {
        _broker = broker;
    }

    [Fact]
    public async Task Plugin_BridgeDevicesMessage_Light_CallsDeviceDiscoveredWithCorrectType()
    {
        Assert.SkipUnless(_broker.IsAvailable, "Test MQTT broker not available. Start docker-compose.test.yml.");

        var hostServices = CreateHostServices(out var deviceEvents);
        await using var plugin = CreatePlugin(hostServices);
        await plugin.StartAsync(CancellationToken.None);
        await WaitForConnectionAsync(plugin);

        var payload = BuildBridgeDevicesPayload("0xlight01", "kitchen_light", [
            """{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}""",
            """{"type":"numeric","name":"brightness","property":"brightness","access":7,"value_min":0,"value_max":254}"""
        ]);

        await _broker.PublishAsync("zigbee2mqtt/bridge/devices", payload);
        await Task.Delay(800);

        await deviceEvents.Received(1).DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d is DiscoveredLightDevice && d.SourceId == "0xlight01"),
            Arg.Any<CancellationToken>());

        await plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Plugin_BridgeDevicesMessage_Switch_CallsDeviceDiscoveredWithCorrectType()
    {
        Assert.SkipUnless(_broker.IsAvailable, "Test MQTT broker not available. Start docker-compose.test.yml.");

        var hostServices = CreateHostServices(out var deviceEvents);
        await using var plugin = CreatePlugin(hostServices);
        await plugin.StartAsync(CancellationToken.None);
        await WaitForConnectionAsync(plugin);

        var payload = BuildBridgeDevicesPayload("0xswitch01", "hallway_switch", [
            """{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}"""
        ]);

        await _broker.PublishAsync("zigbee2mqtt/bridge/devices", payload);
        await Task.Delay(800);

        await deviceEvents.Received(1).DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d is DiscoveredSwitchDevice && d.SourceId == "0xswitch01"),
            Arg.Any<CancellationToken>());

        await plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Plugin_BridgeDevicesMessage_Sensor_CallsDeviceDiscoveredWithCorrectType()
    {
        Assert.SkipUnless(_broker.IsAvailable, "Test MQTT broker not available. Start docker-compose.test.yml.");

        var hostServices = CreateHostServices(out var deviceEvents);
        await using var plugin = CreatePlugin(hostServices);
        await plugin.StartAsync(CancellationToken.None);
        await WaitForConnectionAsync(plugin);

        var payload = BuildBridgeDevicesPayload("0xsensor01", "bedroom_sensor", [
            """{"type":"numeric","name":"temperature","property":"temperature","access":1,"unit":"°C"}""",
            """{"type":"numeric","name":"humidity","property":"humidity","access":1,"unit":"%"}"""
        ]);

        await _broker.PublishAsync("zigbee2mqtt/bridge/devices", payload);
        await Task.Delay(800);

        await deviceEvents.Received(1).DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d is DiscoveredSensorDevice && d.SourceId == "0xsensor01"),
            Arg.Any<CancellationToken>());

        await plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Plugin_AvailabilityMessage_PlainString_Online_CallsDeviceAvailabilityChanged()
    {
        Assert.SkipUnless(_broker.IsAvailable, "Test MQTT broker not available. Start docker-compose.test.yml.");

        var hostServices = CreateHostServices(out var deviceEvents);
        await using var plugin = CreatePlugin(hostServices);
        await plugin.StartAsync(CancellationToken.None);
        await WaitForConnectionAsync(plugin);

        await _broker.PublishAsync("zigbee2mqtt/kitchen_light/availability", "online");
        await Task.Delay(500);

        await deviceEvents.Received(1).DeviceAvailabilityChangedAsync("kitchen_light", true, Arg.Any<CancellationToken>());

        await plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Plugin_AvailabilityMessage_PlainString_Offline_CallsDeviceAvailabilityChanged()
    {
        Assert.SkipUnless(_broker.IsAvailable, "Test MQTT broker not available. Start docker-compose.test.yml.");

        var hostServices = CreateHostServices(out var deviceEvents);
        await using var plugin = CreatePlugin(hostServices);
        await plugin.StartAsync(CancellationToken.None);
        await WaitForConnectionAsync(plugin);

        await _broker.PublishAsync("zigbee2mqtt/kitchen_light/availability", "offline");
        await Task.Delay(500);

        await deviceEvents.Received(1).DeviceAvailabilityChangedAsync("kitchen_light", false, Arg.Any<CancellationToken>());

        await plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Plugin_AvailabilityMessage_JsonFormat_Online_CallsDeviceAvailabilityChanged()
    {
        Assert.SkipUnless(_broker.IsAvailable, "Test MQTT broker not available. Start docker-compose.test.yml.");

        var hostServices = CreateHostServices(out var deviceEvents);
        await using var plugin = CreatePlugin(hostServices);
        await plugin.StartAsync(CancellationToken.None);
        await WaitForConnectionAsync(plugin);

        await _broker.PublishAsync("zigbee2mqtt/bedroom_sensor/availability", """{"state":"online"}""");
        await Task.Delay(500);

        await deviceEvents.Received(1).DeviceAvailabilityChangedAsync("bedroom_sensor", true, Arg.Any<CancellationToken>());

        await plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Plugin_AvailabilityMessage_JsonFormat_Offline_CallsDeviceAvailabilityChanged()
    {
        Assert.SkipUnless(_broker.IsAvailable, "Test MQTT broker not available. Start docker-compose.test.yml.");

        var hostServices = CreateHostServices(out var deviceEvents);
        await using var plugin = CreatePlugin(hostServices);
        await plugin.StartAsync(CancellationToken.None);
        await WaitForConnectionAsync(plugin);

        await _broker.PublishAsync("zigbee2mqtt/bedroom_sensor/availability", """{"state":"offline"}""");
        await Task.Delay(500);

        await deviceEvents.Received(1).DeviceAvailabilityChangedAsync("bedroom_sensor", false, Arg.Any<CancellationToken>());

        await plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Plugin_StateMessage_CallsDeviceStateChanged()
    {
        Assert.SkipUnless(_broker.IsAvailable, "Test MQTT broker not available. Start docker-compose.test.yml.");

        var hostServices = CreateHostServices(out var deviceEvents);
        await using var plugin = CreatePlugin(hostServices);
        await plugin.StartAsync(CancellationToken.None);
        await WaitForConnectionAsync(plugin);

        var statePayload = """{"state":"ON","brightness":200}""";
        await _broker.PublishAsync("zigbee2mqtt/kitchen_light", statePayload);
        await Task.Delay(500);

        await deviceEvents.Received(1).DeviceStateChangedAsync("kitchen_light", statePayload, Arg.Any<CancellationToken>());

        await plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Plugin_SendDeviceCommandAsync_PublishesToCorrectTopicAndPayload()
    {
        Assert.SkipUnless(_broker.IsAvailable, "Test MQTT broker not available. Start docker-compose.test.yml.");

        var hostServices = CreateHostServices(out _);
        await using var plugin = CreatePlugin(hostServices);
        await plugin.StartAsync(CancellationToken.None);
        await WaitForConnectionAsync(plugin);

        var receivedTopics = new List<string>();
        var receivedPayloads = new List<string>();

        var factory = new MqttClientFactory();
        using var subscriber = factory.CreateMqttClient();
        await subscriber.ConnectAsync(new MqttClientOptionsBuilder()
            .WithTcpServer(_broker.Host, _broker.Port)
            .WithCredentials(_broker.Username, _broker.Password)
            .Build());
        await subscriber.SubscribeAsync("zigbee2mqtt/+/set");
        subscriber.ApplicationMessageReceivedAsync += args =>
        {
            receivedTopics.Add(args.ApplicationMessage.Topic);
            receivedPayloads.Add(args.ApplicationMessage.ConvertPayloadToString() ?? "");
            return Task.CompletedTask;
        };

        var commandPayload = """{"state":"ON","brightness":128}""";
        await plugin.SendDeviceCommandAsync("kitchen_light", "state", commandPayload, CancellationToken.None);
        await Task.Delay(500);

        receivedTopics.Should().Contain("zigbee2mqtt/kitchen_light/set");
        var idx = receivedTopics.IndexOf("zigbee2mqtt/kitchen_light/set");
        receivedPayloads[idx].Should().Be(commandPayload);

        await subscriber.DisconnectAsync();
        await plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Plugin_BridgeStateMessage_Online_SetsHealthToHealthy()
    {
        Assert.SkipUnless(_broker.IsAvailable, "Test MQTT broker not available. Start docker-compose.test.yml.");

        var hostServices = CreateHostServices(out _);
        await using var plugin = CreatePlugin(hostServices);
        await plugin.StartAsync(CancellationToken.None);
        await WaitForConnectionAsync(plugin);

        await _broker.PublishAsync("zigbee2mqtt/bridge/state", "online");
        await Task.Delay(500);

        var health = plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.Healthy);

        await plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Plugin_BridgeStateMessage_Offline_SetsHealthToUnhealthy()
    {
        Assert.SkipUnless(_broker.IsAvailable, "Test MQTT broker not available. Start docker-compose.test.yml.");

        var hostServices = CreateHostServices(out _);
        await using var plugin = CreatePlugin(hostServices);
        await plugin.StartAsync(CancellationToken.None);
        await WaitForConnectionAsync(plugin);

        await _broker.PublishAsync("zigbee2mqtt/bridge/state", "offline");
        await Task.Delay(500);

        var health = plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.Unhealthy);

        await plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Plugin_MultipleDevicesInBridgePayload_DiscoverAllThreeTypes()
    {
        Assert.SkipUnless(_broker.IsAvailable, "Test MQTT broker not available. Start docker-compose.test.yml.");

        var hostServices = CreateHostServices(out var deviceEvents);
        await using var plugin = CreatePlugin(hostServices);
        await plugin.StartAsync(CancellationToken.None);
        await WaitForConnectionAsync(plugin);

        var payload = """
        [
          {
            "ieee_address": "0xmulti01", "friendly_name": "device_one", "type": "EndDevice",
            "definition": { "model": "LightModel", "exposes": [
              {"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"},
              {"type":"numeric","name":"brightness","property":"brightness","access":7}
            ]}
          },
          {
            "ieee_address": "0xmulti02", "friendly_name": "device_two", "type": "EndDevice",
            "definition": { "model": "SwitchModel", "exposes": [
              {"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}
            ]}
          },
          {
            "ieee_address": "0xmulti03", "friendly_name": "device_three", "type": "EndDevice",
            "definition": { "model": "SensorModel", "exposes": [
              {"type":"numeric","name":"temperature","property":"temperature","access":1}
            ]}
          }
        ]
        """;

        await _broker.PublishAsync("zigbee2mqtt/bridge/devices", payload);
        await Task.Delay(800);

        await deviceEvents.Received(1).DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d is DiscoveredLightDevice && d.SourceId == "0xmulti01"),
            Arg.Any<CancellationToken>());
        await deviceEvents.Received(1).DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d is DiscoveredSwitchDevice && d.SourceId == "0xmulti02"),
            Arg.Any<CancellationToken>());
        await deviceEvents.Received(1).DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d is DiscoveredSensorDevice && d.SourceId == "0xmulti03"),
            Arg.Any<CancellationToken>());

        await plugin.StopAsync(CancellationToken.None);
    }

    private Zigbee2MqttPlugin CreatePlugin(IPluginHostServices hostServices)
    {
        return new Zigbee2MqttPlugin(Guid.NewGuid(), new Dictionary<string, string>
        {
            ["Host"] = _broker.Host,
            ["Port"] = _broker.Port.ToString(),
            ["TopicPrefix"] = "zigbee2mqtt",
            ["Username"] = _broker.Username ?? "",
            ["Password"] = _broker.Password ?? ""
        }, hostServices);
    }

    private static IPluginHostServices CreateHostServices(out IDeviceEventSink deviceEvents)
    {
        var events = Substitute.For<IDeviceEventSink>();
        deviceEvents = events;
        var hostServices = Substitute.For<IPluginHostServices>();
        hostServices.DeviceEvents.Returns(events);
        hostServices.Logger.Returns(NullLogger.Instance);
        hostServices.ReplicaId.Returns("integration");
        hostServices.TryGet<IMqttBroker>().Returns((IMqttBroker?)null);
        hostServices.TryGet<IPluginConnectionOwnership>().Returns(new FakeIngestOwnership());
        return hostServices;
    }

    private static string BuildBridgeDevicesPayload(string ieeeAddress, string friendlyName, string[] exposeJsons)
    {
        var exposesJson = string.Join(",", exposeJsons);
        return $$"""
        [
          {
            "ieee_address": "{{ieeeAddress}}",
            "friendly_name": "{{friendlyName}}",
            "type": "EndDevice",
            "definition": {
              "model": "TestModel",
              "exposes": [{{exposesJson}}]
            }
          }
        ]
        """;
    }

    private static async Task WaitForConnectionAsync(Zigbee2MqttPlugin plugin, int timeoutMs = 5000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var health = plugin.GetHealth();
            if (health.Status == PluginHealthStatus.Healthy)
            {
                return;
            }
            await Task.Delay(100);
        }
        throw new TimeoutException("Plugin did not connect within the expected timeout.");
    }
}

[CollectionDefinition("Zigbee2MqttBroker")]
public sealed class Zigbee2MqttBrokerCollection : ICollectionFixture<Zigbee2MqttBrokerFixture>;
