namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class RawCommandTests
{
    private const string RelayWithPayloads = """
        {"name":"Relay","uniq_id":"relay_1","cmd_t":"relay/set","stat_t":"relay/state","pl_on":"1","pl_off":"0","dev":{"ids":"relay"}}
        """;

    private const string PlainRelay = """
        {"name":"Relay","uniq_id":"relay_1","cmd_t":"relay/set","stat_t":"relay/state","dev":{"ids":"relay"}}
        """;

    private static async Task<PluginHarness> RelayAsync(string config)
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/switch/relay/config", config, retained: false, default);
        return harness;
    }

    [Fact]
    public async Task Commands_under_way_when_the_plugin_is_disposed_run_to_their_end()
    {
        var harness = await RelayAsync(PlainRelay);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Connection.PublishAsync(Arg.Any<Reeve.Plugins.Shared.Mqtt.MqttOutboundMessage>(), Arg.Any<CancellationToken>()).Returns(release.Task);
        var publishing = harness.Plugin.SendDeviceCommandAsync("relay", "raw", """{"state":true}""", default);
        var queued = harness.Plugin.SendDeviceCommandAsync("relay", "raw", """{"state":false}""", default);

        await harness.Plugin.DisposeAsync();
        release.SetResult();

        await Task.WhenAll(publishing, queued).WaitAsync(TimeSpan.FromSeconds(5));
        harness.Published.Select(message => message.Payload).Should().Equal("ON", "OFF");
    }

    [Theory]
    [InlineData("true", "1")]
    [InlineData("false", "0")]
    [InlineData("\"on\"", "1")]
    [InlineData("\"TRUE\"", "1")]
    [InlineData("\"1\"", "1")]
    [InlineData("\"Off\"", "0")]
    [InlineData("\"false\"", "0")]
    [InlineData("\"0\"", "0")]
    [InlineData("\"toggle\"", "toggle")]
    [InlineData("5", "5")]
    [InlineData("{\"a\":1}", "{\"a\":1}")]
    public async Task A_raw_value_is_sent_as_the_payload_the_device_declared_for_it(string value, string expected)
    {
        var harness = await RelayAsync(RelayWithPayloads);

        await harness.Plugin.SendDeviceCommandAsync("relay", "raw", $$"""{"state":{{value}}}""", default);

        harness.Published.Should().ContainSingle()
            .Which.Should().Match<Reeve.Plugins.Shared.Mqtt.MqttOutboundMessage>(m => m.Topic == "relay/set" && m.Payload == expected);
    }

    [Theory]
    [InlineData("true", "ON")]
    [InlineData("\"off\"", "OFF")]
    public async Task A_raw_on_or_off_falls_back_to_the_home_assistant_default_payloads(string value, string expected)
    {
        var harness = await RelayAsync(PlainRelay);

        await harness.Plugin.SendDeviceCommandAsync("relay", "raw", $$"""{"state":{{value}}}""", default);

        harness.Published.Should().ContainSingle().Which.Payload.Should().Be(expected);
    }

    [Fact]
    public async Task A_raw_command_that_is_not_json_is_refused_as_a_bad_argument_and_publishes_nothing()
    {
        var harness = await RelayAsync(PlainRelay);

        var send = () => harness.Plugin.SendDeviceCommandAsync("relay", "raw", "state=on", default);

        (await send.Should().ThrowAsync<ArgumentException>().WithParameterName("payloadJson"))
            .Which.Message.Should().Contain("must be a JSON object").And.Contain("it is not valid JSON");
        harness.Published.Should().BeEmpty();
    }

    [Theory]
    [InlineData("[true]", "it is a JSON array")]
    [InlineData("\"ON\"", "it is a JSON string")]
    [InlineData("1", "it is a JSON number")]
    [InlineData("true", "it is a JSON boolean")]
    [InlineData("null", "it is JSON null")]
    [InlineData("""{"state":"ON","state":"OFF"}""", "it names the key 'state' more than once")]
    [InlineData("""{"state":"ON","State":"OFF"}""", "it names the key 'state' more than once")]
    public async Task A_raw_command_that_is_not_one_json_object_is_refused_as_a_bad_argument_that_says_why_and_publishes_nothing(
        string payload, string reason)
    {
        var harness = await RelayAsync(PlainRelay);

        var send = () => harness.Plugin.SendDeviceCommandAsync("relay", "raw", payload, default);

        (await send.Should().ThrowAsync<ArgumentException>().WithParameterName("payloadJson"))
            .Which.Message.Should().Contain("must be a JSON object").And.Contain(reason);
        harness.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task A_raw_command_that_is_not_one_json_object_is_refused_before_its_device_is_looked_up()
    {
        var harness = await PluginHarness.StartAsync();

        var send = () => harness.Plugin.SendDeviceCommandAsync("unknown", "raw", "[true]", default);

        (await send.Should().ThrowAsync<ArgumentException>().WithParameterName("payloadJson"))
            .Which.Message.Should().Contain("it is a JSON array");
    }

    [Fact]
    public async Task A_raw_command_for_a_json_light_sends_its_light_keys_as_one_json_command()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/strip/config", """
            {"name":"Strip","uniq_id":"strip_1","schema":"json","cmd_t":"strip/set","stat_t":"strip/state","brightness":true,
             "effect_command_topic":"strip/effect/set","effect_list":["rainbow"],"dev":{"ids":"strip"}}
            """, retained: false, default);

        await harness.Plugin.SendDeviceCommandAsync("strip", "raw", """{"brightness":120,"state":"ON"}""", default);

        harness.Published.Should().ContainSingle()
            .Which.Should().Match<Reeve.Plugins.Shared.Mqtt.MqttOutboundMessage>(m =>
                m.Topic == "strip/set" && m.Payload == """{"brightness":120,"state":"ON"}""");
    }
}
