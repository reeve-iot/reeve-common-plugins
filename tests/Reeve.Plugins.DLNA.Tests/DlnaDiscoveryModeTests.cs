using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public sealed class DlnaDiscoveryModeTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData("both")]
    [InlineData("Static")]
    public async Task A_discovery_mode_the_plugin_does_not_know_is_reported_and_nothing_starts(string mode)
    {
        var scans = 0;
        var plugin = new DlnaPlugin(Guid.NewGuid(), new Dictionary<string, string> { ["DiscoveryMode"] = mode }, Host())
        {
            SsdpSearch = _ =>
            {
                Interlocked.Increment(ref scans);
                return Task.FromResult<IReadOnlyList<string>>([]);
            },
        };

        await plugin.StartAsync(default);
        try
        {
            var health = plugin.GetHealth();
            health.Status.Should().Be(PluginHealthStatus.NotConfigured);
            health.Message.Should().Contain($"'{mode}'");
            Volatile.Read(ref scans).Should().Be(0);
        }
        finally
        {
            await plugin.StopAsync(default);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Both")]
    public async Task The_default_mode_scans_with_ssdp(string? mode)
    {
        var scanned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var config = mode is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["DiscoveryMode"] = mode };
        var plugin = new DlnaPlugin(Guid.NewGuid(), config, Host())
        {
            SsdpSearch = _ =>
            {
                scanned.TrySetResult();
                return Task.FromResult<IReadOnlyList<string>>([]);
            },
        };

        await plugin.StartAsync(default);
        try
        {
            await scanned.Task.WaitAsync(Guard);
            plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        }
        finally
        {
            await plugin.StopAsync(default);
        }
    }

    [Fact]
    public async Task The_static_only_mode_keeps_the_static_renderers_and_does_not_scan()
    {
        await using var device = new MockUpnpRenderer();
        var scans = 0;
        var plugin = new DlnaPlugin(
            Guid.NewGuid(),
            new Dictionary<string, string> { ["DiscoveryMode"] = "StaticOnly", ["StaticRenderers"] = device.DescriptionUrl, ["PollIntervalSeconds"] = "60" },
            Host())
        {
            SsdpSearch = _ =>
            {
                Interlocked.Increment(ref scans);
                return Task.FromResult<IReadOnlyList<string>>([]);
            },
        };

        await plugin.StartAsync(default);
        try
        {
            var deadline = DateTimeOffset.UtcNow + Guard;
            while (await RendererCountAsync(plugin) == 0 && DateTimeOffset.UtcNow < deadline)
                await Task.Delay(25);
            (await RendererCountAsync(plugin)).Should().Be(1, "the static renderer still connects");
            plugin.GetHealth().Status.Should().NotBe(PluginHealthStatus.NotConfigured);
            Volatile.Read(ref scans).Should().Be(0);
        }
        finally
        {
            await plugin.StopAsync(default);
        }
    }

    [Fact]
    public async Task Every_mode_the_form_offers_starts_the_plugin()
    {
        var field = new DlnaPluginFactory().ConfigurationSchema.Single(f => f.Name == "DiscoveryMode");

        field.Type.Should().Be(PluginConfigFieldType.Select);
        field.Options.Should().NotBeNullOrEmpty();
        field.Options!.Select(o => o.Value).Should().Contain(field.DefaultValue);
        foreach (var option in field.Options!)
        {
            var plugin = new DlnaPlugin(
                Guid.NewGuid(), new Dictionary<string, string> { ["DiscoveryMode"] = option.Value }, Host())
            {
                SsdpSearch = _ => Task.FromResult<IReadOnlyList<string>>([]),
            };
            await plugin.StartAsync(default);
            try
            {
                plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy, option.Value);
            }
            finally
            {
                await plugin.StopAsync(default);
            }
        }
    }

    private static async Task<int> RendererCountAsync(DlnaPlugin plugin) =>
        (int)(await plugin.CollectAsync(default))["discoveredRendererCount"]!;

    private static FakePluginHostServices Host() =>
        new FakePluginHostServices().With<IHttpEgress>(new FakeHttpEgress());
}
