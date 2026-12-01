using System.Diagnostics;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HaMqttDiscovery.Mqtt;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class HostileDiscoveryReviewTests
{
    [Fact]
    public async Task A_single_component_config_past_its_limit_is_ignored_unparsed()
    {
        var harness = await PluginHarness.StartAsync();
        var payload = """{"name":"Big","stat_t":"big/state","uniq_id":"big","pad":""" + "\"" + new string('x', HaDiscoveryPayload.MaxComponentConfigChars) + "\"}";

        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/big/config", payload, retained: false, default);

        harness.Discovered.Should().BeEmpty();
        harness.Warnings.Should().ContainSingle(w => w.Contains("over the limit", StringComparison.Ordinal));
    }

    [Fact]
    public void A_device_config_whose_one_component_grows_past_the_component_limit_is_refused()
    {
        var name = new string('x', HaDiscoveryPayload.MaxComponentConfigChars);
        var split = HaDiscoveryPayload.SplitDevice(
            """{"dev":{"ids":"d","name":""" + "\"" + name + "\"}" + ""","cmps":{"a":{"p":"sensor","x":1}}}""", out var refusal);

        split.Should().BeNull();
        refusal.Should().Contain("component 'a'");
    }

    [Fact]
    public void An_overlong_text_field_is_treated_as_absent_and_lists_are_capped()
    {
        var options = string.Join(",", Enumerable.Range(0, 1000).Select(i => $"\"o{i}\""));
        var component = HaComponentConfig.Parse("select", "", "mode",
            """{"name":""" + "\"" + new string('n', HaComponentConfig.MaxFieldChars + 1) + "\"" +
            ""","cmd_t":"x/set","uniq_id":"mode","options":[""" + options + "]}");

        component.Should().NotBeNull();
        component!.Name.Should().BeNull();
        component.Options.Should().HaveCount(HaComponentConfig.MaxListEntries);
    }

    [Fact]
    public async Task A_device_config_keeps_no_component_text_once_its_components_are_known()
    {
        var harness = await PluginHarness.StartAsync();
        for (var i = 0; i < HaMqttDiscoveryPlugin.MaxDeviceConfigs; i++)
            await harness.Plugin.ProcessMessageAsync($"homeassistant/device/d{i}/config",
                $$$$"""{"dev":{"ids":"d{{{{i}}}}"},"cmps":{"t":{"p":"binary_sensor","stat_t":"d{{{{i}}}}/s","uniq_id":"d{{{{i}}}}_t"}}}""",
                retained: false, default);

        await harness.Plugin.ProcessMessageAsync("homeassistant/device/one_more/config",
            """{"dev":{"ids":"one_more"},"cmps":{"t":{"p":"binary_sensor","stat_t":"one_more/s","uniq_id":"one_more_t"}}}""",
            retained: false, default);

        harness.Discovered.Should().NotContain(d => d.SourceId == "one_more");
        harness.Warnings.Should().Contain(w => w.Contains("device configs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_component_moved_to_another_object_id_by_its_unique_id_drops_its_old_topic()
    {
        var harness = await PluginHarness.StartAsync();

        for (var i = 0; i < 50; i++)
        {
            await harness.Plugin.ProcessMessageAsync($"homeassistant/binary_sensor/o{i}/config",
                $$$"""{"name":"S","stat_t":"x/{{{i}}}","uniq_id":"same","dev":{"ids":"dev"}}""", retained: false, default);
        }

        await harness.Connection.Received(49).UnsubscribeAsync(Arg.Is<string>(t => t.StartsWith("x/", StringComparison.Ordinal)), Arg.Any<CancellationToken>());
        await harness.Connection.DidNotReceive().UnsubscribeAsync("x/49", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Removing_the_last_reader_of_a_topic_unsubscribes_it()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/binary_sensor/door/config",
            """{"name":"Door","stat_t":"door/state","uniq_id":"door","dev":{"ids":"door"}}""", retained: false, default);

        await harness.Plugin.ProcessMessageAsync("homeassistant/binary_sensor/door/config", "", retained: false, default);

        await harness.Connection.Received(1).UnsubscribeAsync("door/state", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("{{ value_json[99999999999] }}")]
    [InlineData("{{ value_json[١٢] }}")]
    public void A_template_index_that_is_not_a_plain_int_is_refused(string template)
        => HaValueTemplate.TryParse(template, out _).Should().BeFalse();

    [Fact]
    public async Task A_config_with_an_unparsable_index_is_still_discovered_without_the_template()
    {
        var harness = await PluginHarness.StartAsync();

        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/ov/config",
            """{"name":"S","stat_t":"ov/state","val_tpl":"{{ value_json[99999999999] }}","uniq_id":"ov","dev":{"ids":"ov"}}""",
            retained: false, default);

        harness.Warnings.Should().Contain(w => w.Contains("is not supported", StringComparison.Ordinal));
    }

    [Fact]
    public void Repeated_filters_with_trailing_spaces_match_in_linear_time()
    {
        var template = "{{ value" + string.Concat(Enumerable.Repeat("| a  ", 800)) + "}";
        var stopwatch = Stopwatch.StartNew();

        HaValueTemplate.TryParse(template, out _).Should().BeFalse();

        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Concurrent_adds_and_removals_keep_the_component_count_exact()
    {
        var registry = new HaDeviceRegistry();
        HaComponentConfig Component(int i) => new()
        {
            ComponentType = "binary_sensor", ObjectId = $"b{i}", UniqueId = $"b{i}", StateTopic = $"box/b{i}", DeviceSourceId = "box",
        };

        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (var round = 0; round < 500; round++)
            {
                var i = worker * 2;
                registry.AddOrUpdate(Component(i));
                registry.AddOrUpdate(Component(i + 1));
                registry.RemoveComponent("binary_sensor", "", $"b{i}");
                registry.RemoveComponent("binary_sensor", "", $"b{i + 1}");
            }
        })));

        registry.ConfigsParsed.Should().Be(0);
        for (var i = 0; i < HaDeviceRegistry.MaxComponentsPerDevice; i++)
            registry.AddOrUpdate(Component(100 + i)).Should().NotBeNull("no phantom component may count against the limit");
    }
}
