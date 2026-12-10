using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class DebugLogTests
{
    private const string LampConfig = """
        {"name":"Lamp","uniq_id":"lamp_1","cmd_t":"lamp/set","stat_t":"lamp/state","avty_t":"lamp/avail","dev":{"ids":"lamp"}}
        """;

    private static async Task<PluginHarness> LampAsync()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config", LampConfig, retained: false, default);
        return harness;
    }

    private static IEnumerable<string> Debug(PluginHarness harness) =>
        harness.Messages.Where(message => message.Level == LogLevel.Debug).Select(message => message.Message);

    [Fact]
    public async Task A_subscribed_device_topic_is_logged_as_a_state_or_an_availability_topic()
    {
        var harness = await LampAsync();

        Debug(harness).Should().Contain(message => message.EndsWith("Subscribed to state topic lamp/state."))
            .And.Contain(message => message.EndsWith("Subscribed to availability topic lamp/avail."));
    }

    [Fact]
    public async Task A_published_command_is_logged_as_raw_or_typed_by_how_it_was_sent()
    {
        var harness = await LampAsync();

        await harness.Plugin.SendDeviceCommandAsync("lamp", "raw", """{"state":"ON"}""", default);
        await harness.Plugin.SendDeviceCommandAsync(
            "lamp", DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true)), default);

        Debug(harness).Where(message => message.Contains("Published")).Should().SatisfyRespectively(
            raw => raw.Should().EndWith("Published raw command for lamp to lamp/set: ON."),
            typed => typed.Should().EndWith("Published typed command for lamp to lamp/set: ON."));
    }

    [Fact]
    public async Task A_removed_component_is_logged_with_the_device_it_removed()
    {
        var harness = await LampAsync();

        await harness.Plugin.ProcessMessageAsync("homeassistant/light/lamp/config", "", retained: false, default);

        Debug(harness).Should().Contain(message => message.EndsWith("Removed HA component light/lamp. Full device removed: lamp."));
    }
}
