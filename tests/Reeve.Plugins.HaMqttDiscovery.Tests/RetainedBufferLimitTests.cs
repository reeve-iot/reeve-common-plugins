namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class RetainedBufferLimitTests
{
    private static string Config(int i, string name = "S") =>
        "{\"name\":\"" + name + "\",\"stat_t\":\"r/" + i + "\",\"uniq_id\":\"u" + i + "\"}";

    [Fact]
    public async Task A_flood_of_retained_configs_is_buffered_only_up_to_the_limit()
    {
        var config = LoneReplica.Config();
        config["RetainedConfigSettleSeconds"] = "3600";
        config["RetainedConfigSettleMaximumSeconds"] = "3600";
        var harness = await PluginHarness.StartAsync(config);
        var plugin = harness.Plugin;

        for (var i = 0; i < HaMqttDiscoveryPlugin.MaxRetainedConfigs + 10; i++)
            await plugin.ProcessMessageAsync($"homeassistant/binary_sensor/o{i}/config", Config(i), retained: true, default);

        plugin.RetainedConfigCount.Should().Be(HaMqttDiscoveryPlugin.MaxRetainedConfigs);
        plugin.RetainedConfigsActuallyBuffered.Should().Be(HaMqttDiscoveryPlugin.MaxRetainedConfigs);
        harness.Warnings.Should().ContainSingle(w => w.Contains("buffered while retained configs settle", StringComparison.Ordinal));

        await plugin.ProcessMessageAsync("homeassistant/binary_sensor/o0/config", Config(0, "Renamed"), retained: true, default);
        plugin.RetainedConfigCount.Should().Be(HaMqttDiscoveryPlugin.MaxRetainedConfigs, "replacing a buffered config is always allowed");

        await plugin.ProcessMessageAsync("homeassistant/binary_sensor/o1/config", "", retained: true, default);
        plugin.RetainedConfigCount.Should().Be(HaMqttDiscoveryPlugin.MaxRetainedConfigs - 1);

        await plugin.ProcessMessageAsync("homeassistant/binary_sensor/late/config", Config(999_999), retained: true, default);
        plugin.RetainedConfigCount.Should().Be(HaMqttDiscoveryPlugin.MaxRetainedConfigs);
        plugin.RetainedConfigsActuallyBuffered.Should().Be(plugin.RetainedConfigCount);
    }

    [Fact]
    public async Task The_buffer_count_returns_to_zero_once_a_burst_is_flushed()
    {
        var config = LoneReplica.Config();
        config["RetainedConfigSettleSeconds"] = "0.05";
        var harness = await PluginHarness.StartAsync(config);
        var plugin = harness.Plugin;

        for (var i = 0; i < 20; i++)
            await plugin.ProcessMessageAsync($"homeassistant/binary_sensor/o{i}/config", Config(i), retained: true, default);
        plugin.RetainedConfigCount.Should().Be(20);

        await LoneReplica.WaitAsync(() => plugin.RetainedConfigCount == 0);
        plugin.RetainedConfigsActuallyBuffered.Should().Be(0);
        harness.Discovered.Select(d => d.SourceId).Distinct().Should().HaveCount(20);
    }
}
