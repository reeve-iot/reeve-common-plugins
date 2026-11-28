using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class CommandRefusalTests
{
    private const string LampConfig = """
        {"name":"Lamp","uniq_id":"lamp_1","cmd_t":"lamp/set","stat_t":"lamp/state","dev":{"ids":"lamp"}}
        """;

    [Fact]
    public async Task A_typed_command_that_resolves_to_nothing_fails_and_publishes_nothing()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config", LampConfig, retained: false, default);

        var send = () => harness.Plugin.SendDeviceCommandAsync(
            "lamp", DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Number("light.brightness", 50)), default);

        await send.Should().ThrowAsync<NotSupportedException>("the lamp has no brightness topic, so the command did not go out");
        harness.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task A_typed_command_with_one_value_the_device_cannot_take_is_refused_whole()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config", LampConfig, retained: false, default);

        var send = () => harness.Plugin.SendDeviceCommandAsync("lamp", new DeviceCommand(DeviceType.Light,
            [DeviceCommandValue.Toggle("light.isOn", true), DeviceCommandValue.Number("light.brightness", 50)]), default);

        await send.Should().ThrowAsync<NotSupportedException>("the lamp cannot take the brightness");
        harness.Published.Should().BeEmpty("a refused command is never half applied");
    }

    [Fact]
    public async Task A_raw_command_with_a_key_the_device_has_no_topic_for_fails_before_anything_is_published()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config", LampConfig, retained: false, default);

        var send = () => harness.Plugin.SendDeviceCommandAsync("lamp", "raw", """{"state":"ON","level":3}""", default);

        await send.Should().ThrowAsync<NotSupportedException>();
        harness.Published.Should().BeEmpty("a refused command is never half applied");
    }

    [Fact]
    public async Task An_empty_raw_command_fails()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config", LampConfig, retained: false, default);

        var send = () => harness.Plugin.SendDeviceCommandAsync("lamp", "raw", "{}", default);

        await send.Should().ThrowAsync<NotSupportedException>();
        harness.Published.Should().BeEmpty();
    }
}
