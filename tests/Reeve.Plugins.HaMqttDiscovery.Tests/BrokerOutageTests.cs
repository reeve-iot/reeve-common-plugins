using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class BrokerOutageTests
{
    private const string Lamp = """{"uniq_id":"lamp","stat_t":"lamp/state","cmd_t":"lamp/set"}""";
    private const string Fan = """{"uniq_id":"fan","stat_t":"fan/state","cmd_t":"fan/set","avty_t":"fan/lwt"}""";
    private const string FanWithoutAvailability = """{"uniq_id":"fan","stat_t":"fan/state","cmd_t":"fan/set"}""";

    [Fact]
    public async Task Every_device_goes_offline_with_the_broker_and_returns_with_it()
    {
        var harness = await StartAsync();
        await ReceiveAsync(harness, "fan/lwt", "online");

        var lost = await ReportsOfAsync(harness, () => harness.Options!.LinkLost!(default));
        var restored = await ReportsOfAsync(harness, () => harness.Options!.LinkRestored!(default));

        lost.Should().BeEquivalentTo([("lamp", false), ("fan", false)]);
        restored.Should().BeEquivalentTo([("lamp", true), ("fan", true)]);
    }

    [Fact]
    public async Task A_device_that_was_offline_before_the_outage_stays_offline_after_it()
    {
        var harness = await StartAsync();
        await ReceiveAsync(harness, "fan/lwt", "offline");
        await harness.Options!.LinkLost!(default);

        var restored = await ReportsOfAsync(harness, () => harness.Options!.LinkRestored!(default));

        restored.Should().Equal(("lamp", true));
    }

    [Fact]
    public async Task A_device_that_no_longer_has_an_availability_topic_returns_with_the_broker()
    {
        var harness = await StartAsync();
        await ReceiveAsync(harness, "fan/lwt", "offline");
        await ReceiveAsync(harness, "homeassistant/switch/fan/config", FanWithoutAvailability);
        await harness.Options!.LinkLost!(default);

        var restored = await ReportsOfAsync(harness, () => harness.Options!.LinkRestored!(default));

        restored.Should().Contain(("fan", true));
    }

    [Theory]
    [InlineData("fan/state", "ON")]
    [InlineData("homeassistant/switch/fan/config", """{"uniq_id":"fan","name":"Fan","stat_t":"fan/state","cmd_t":"fan/set","avty_t":"fan/lwt"}""")]
    public async Task A_replayed_state_or_a_new_config_does_not_bring_an_offline_device_back(string topic, string payload)
    {
        var harness = await StartAsync();
        await ReceiveAsync(harness, "fan/lwt", "offline");

        var reports = await ReportsOfAsync(harness, () => ReceiveAsync(harness, topic, payload, retained: topic == "fan/state"));

        reports.Should().Equal(("fan", false));
    }

    [Fact]
    public async Task A_message_still_being_handled_when_the_link_is_lost_leaves_its_device_offline()
    {
        var harness = await StartAsync();
        await harness.Options!.LinkLost!(default);

        var reports = await ReportsOfAsync(harness, async () =>
        {
            await ReceiveAsync(harness, "lamp/state", "ON");
            await ReceiveAsync(harness, "fan/lwt", "online");
        });

        reports.Should().Equal(("lamp", false));
        (await ReportsOfAsync(harness, () => harness.Options!.LinkRestored!(default))).Should().Contain(("fan", true));
    }

    [Fact]
    public async Task A_device_is_not_described_again_while_the_broker_is_gone()
    {
        var harness = await StartAsync();
        await harness.Options!.LinkLost!(default);

        (await harness.Plugin.RedescribeDeviceAsync("lamp", new RedescribeOptions(), default)).Should().BeOfType<RedescribeResult.Unreachable>();

        await harness.Options!.LinkRestored!(default);
        (await harness.Plugin.RedescribeDeviceAsync("lamp", new RedescribeOptions(), default)).Should().BeOfType<RedescribeResult.Described>();
    }

    [Fact]
    public async Task Stopping_the_plugin_reports_no_device_offline()
    {
        var harness = await StartAsync();

        var reports = await ReportsOfAsync(harness, () => harness.Plugin.StopAsync(default));

        reports.Should().BeEmpty();
    }

    private static async Task<PluginHarness> StartAsync()
    {
        var harness = await PluginHarness.StartAsync();
        await ReceiveAsync(harness, "homeassistant/switch/lamp/config", Lamp);
        await ReceiveAsync(harness, "homeassistant/switch/fan/config", Fan);
        return harness;
    }

    private static Task ReceiveAsync(PluginHarness harness, string topic, string payload, bool retained = false) =>
        harness.Plugin.ProcessMessageAsync(topic, payload, retained, default);

    private static async Task<IReadOnlyList<(string SourceId, bool Online)>> ReportsOfAsync(PluginHarness harness, Func<Task> act)
    {
        var before = harness.Availability.Count;
        await act();
        return harness.Availability.Skip(before).ToArray();
    }
}
