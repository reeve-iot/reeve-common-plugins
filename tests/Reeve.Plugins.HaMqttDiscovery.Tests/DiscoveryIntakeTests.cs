using System.Text.Json;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Shared.Mqtt;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class DiscoveryIntakeTests
{
    private const string RelayConfig = """
        {"name":"Relay","uniq_id":"relay_1","cmd_t":"relay/set","stat_t":"relay/state","avty_t":"relay/avail","dev":{"ids":"relay"}}
        """;

    [Fact]
    public async Task A_component_config_that_cannot_be_read_is_reported_and_discovers_nothing()
    {
        var harness = await PluginHarness.StartAsync();

        await harness.Plugin.ProcessMessageAsync("homeassistant/switch/node/relay/config", "{not json", retained: false, default);

        harness.Discovered.Should().BeEmpty();
        harness.Warnings.Should().ContainSingle()
            .Which.Should().Contain("Failed to parse discovery config for switch/node/relay");
    }

    [Fact]
    public async Task A_template_schema_light_is_skipped_with_a_warning()
    {
        var harness = await PluginHarness.StartAsync();

        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config",
            """{"name":"Lamp","uniq_id":"lamp_1","schema":"template","cmd_t":"lamp/set","dev":{"ids":"lamp"}}""", retained: false, default);

        harness.Discovered.Should().BeEmpty();
        harness.Warnings.Should().ContainSingle()
            .Which.Should().Contain("Skipped light /lamp: the template light schema is not supported");
    }

    [Theory]
    [InlineData("homeassistant/switch/a/b/c/config")]
    [InlineData("homeassistant/switch/relay/state")]
    [InlineData("homeassistant/switch/relay")]
    [InlineData("homeassistantx/switch/relay/config")]
    [InlineData("other/switch/relay/config")]
    [InlineData(" ")]
    public async Task A_topic_that_is_not_a_discovery_config_topic_is_ignored(string topic)
    {
        var harness = await PluginHarness.StartAsync();

        await harness.Plugin.ProcessMessageAsync(topic, RelayConfig, retained: false, default);

        harness.Discovered.Should().BeEmpty();
        harness.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData("HomeAssistant/switch/relay/CONFIG")]
    [InlineData("homeassistant/switch/node/relay/config")]
    public async Task A_discovery_topic_matches_its_prefix_and_suffix_in_any_case_with_or_without_a_node(string topic)
    {
        var harness = await PluginHarness.StartAsync();

        await harness.Plugin.ProcessMessageAsync(topic, RelayConfig, retained: false, default);

        harness.Discovered.Should().ContainSingle().Which.SourceId.Should().Be("relay");
    }

    [Fact]
    public async Task A_device_config_with_too_many_components_is_refused_with_the_reason()
    {
        var harness = await PluginHarness.StartAsync();
        var components = Enumerable.Range(0, HaDiscoveryPayload.MaxDeviceComponents + 1)
            .ToDictionary(i => $"c{i}", i => (object)new { p = "sensor", uniq_id = $"c{i}", stat_t = $"multi/{i}" });
        var payload = JsonSerializer.Serialize(new { dev = new { ids = "multi" }, cmps = components });

        await harness.Plugin.ProcessMessageAsync("homeassistant/device/multi/config", payload, retained: false, default);

        harness.Discovered.Should().BeEmpty();
        harness.Warnings.Should().ContainSingle()
            .Which.Should().Contain("Ignored device discovery config /multi: it declares");
    }

    [Fact]
    public async Task A_component_past_the_per_device_limit_is_ignored_with_a_warning()
    {
        var harness = await PluginHarness.StartAsync();
        for (var i = 0; i <= HaDeviceRegistry.MaxComponentsPerDevice; i++)
        {
            await harness.Plugin.ProcessMessageAsync($"homeassistant/sensor/s{i}/config",
                $$$"""{"uniq_id":"s{{{i}}}","stat_t":"multi/{{{i}}}","dev":{"ids":"multi"}}""", retained: false, default);
        }

        harness.Discovered.Should().HaveCount(HaDeviceRegistry.MaxComponentsPerDevice);
        harness.Warnings.Should().ContainSingle()
            .Which.Should().Contain($"Ignored sensor/s{HaDeviceRegistry.MaxComponentsPerDevice} of multi: a device may have at most");
    }

    [Fact]
    public async Task An_availability_payload_that_is_neither_available_nor_not_available_is_ignored()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/switch/relay/config", RelayConfig, retained: false, default);

        await harness.Plugin.ProcessMessageAsync("relay/avail", "maybe", retained: false, default);
        await harness.Plugin.ProcessMessageAsync("relay/avail", "offline", retained: false, default);
        await harness.Plugin.ProcessMessageAsync("relay/avail", " online ", retained: false, default);

        harness.Availability.Should().Equal(("relay", false), ("relay", true));
    }

    [Fact]
    public async Task A_device_state_is_reported_as_one_json_object_that_keeps_text_as_strings_and_numbers_as_numbers()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/temp/config",
            """{"uniq_id":"temp","stat_t":"room/temp","dev_cla":"temperature","unit_of_meas":"°C","dev":{"ids":"room"}}""", retained: false, default);
        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/mode/config",
            """{"uniq_id":"mode","stat_t":"room/mode","dev":{"ids":"room"}}""", retained: false, default);

        await harness.Plugin.ProcessMessageAsync("room/temp", "21.5", retained: false, default);
        await harness.Plugin.ProcessMessageAsync("room/mode", "eco {", retained: false, default);

        var raw = harness.RawStates.Last(state => state.SourceId == "room").Raw;
        using var document = JsonDocument.Parse(raw!);
        var values = document.RootElement.EnumerateObject().Select(property => property.Value).ToArray();
        values.Should().Contain(value => value.ValueKind == JsonValueKind.Number && value.GetRawText() == "21.5");
        values.Should().Contain(value => value.ValueKind == JsonValueKind.String && value.GetString() == "eco {");
    }

    [Fact]
    public async Task A_device_topic_that_cannot_be_subscribed_is_reported_and_the_device_is_still_discovered()
    {
        var harness = await PluginHarness.StartAsync();
        harness.Connection.SubscribeAsync(Arg.Is<MqttSubscription>(s => s.TopicFilter == "relay/state"), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("broker refused")));

        await harness.Plugin.ProcessMessageAsync("homeassistant/switch/relay/config", RelayConfig, retained: false, default);

        harness.Discovered.Should().ContainSingle().Which.SourceId.Should().Be("relay");
        harness.Warnings.Should().ContainSingle().Which.Should().Contain("Failed to subscribe to topic relay/state");
    }

    [Fact]
    public async Task A_removed_device_is_reported_even_when_its_topics_cannot_be_unsubscribed()
    {
        var harness = await PluginHarness.StartAsync();
        harness.Connection.UnsubscribeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("broker gone")));
        await harness.Plugin.ProcessMessageAsync("homeassistant/switch/relay/config", RelayConfig, retained: false, default);

        await harness.Plugin.ProcessMessageAsync("homeassistant/switch/relay/config", "", retained: false, default);

        harness.Removed.Should().Equal("relay");
        await harness.Connection.Received().UnsubscribeAsync("relay/state", Arg.Any<CancellationToken>());
        harness.Warnings.Should().BeEmpty();
    }
}
