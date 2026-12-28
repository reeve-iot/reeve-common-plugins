using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.DLNA;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public class DlnaConnectionOwnershipTests
{
    private static Dictionary<string, string> Config() => new()
    {
        ["DiscoveryMode"] = "StaticOnly",
        ["ScanIntervalMinutes"] = "5",
        ["PollIntervalSeconds"] = "10",
    };

    private static RendererDescription Desc(string udn) => new(
        udn, "Renderer",
        "http://127.0.0.1:1/rootDesc.xml",
        "http://127.0.0.1:1/AVTransport/control",
        "http://127.0.0.1:1/RenderingControl/control");

    [Fact]
    public async Task Does_not_connect_when_another_replica_owns_the_renderer()
    {
        var host = new FakePluginHostServices()
            .With<IHttpEgress>(new FakeHttpEgress())
            .With<IPluginConnectionOwnership>(new FakeOwnership(granted: false));
        var plugin = new DlnaPlugin(Guid.NewGuid(), Config(), host);
        await plugin.StartAsync(default);

        await plugin.ConnectToDeviceAsync(Desc("uuid:owned-elsewhere"), volumeMax: 100);

        var diag = await plugin.CollectAsync(default);
        ((int)diag["discoveredRendererCount"]!).Should().Be(0,
            "a replica that does not own the renderer must not start a connection");
        await plugin.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_known_renderer_seen_at_a_new_address_is_reconnected_there()
    {
        await using var oldAddress = new MockUpnpRenderer { Udn = "uuid:moved" };
        await using var newAddress = new MockUpnpRenderer { Udn = "uuid:moved" };
        var host = new FakePluginHostServices()
            .With<IHttpEgress>(new FakeHttpEgress())
            .With<IPluginConnectionOwnership>(new FakeOwnership(granted: true));
        var plugin = new DlnaPlugin(Guid.NewGuid(), Config(), host);
        await plugin.StartAsync(default);

        await plugin.ConnectToDeviceAsync(At("uuid:moved", oldAddress), volumeMax: 100);
        await WaitUntil(() => !oldAddress.ReceivedActions.IsEmpty);
        await plugin.ConnectToDeviceAsync(At("uuid:moved", newAddress), volumeMax: 100);
        await WaitUntil(() => !newAddress.ReceivedActions.IsEmpty);

        newAddress.ReceivedActions.Should().NotBeEmpty("the renderer is polled at the address discovery reported last");
        ((int)(await plugin.CollectAsync(default))["discoveredRendererCount"]!).Should().Be(1);
        await plugin.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static RendererDescription At(string udn, MockUpnpRenderer device) => new(
        udn, "Renderer",
        $"http://127.0.0.1:{device.Port}/rootDesc.xml",
        $"http://127.0.0.1:{device.Port}/AVTransport/control",
        $"http://127.0.0.1:{device.Port}/RenderingControl/control");

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException("Condition was not met within the timeout.");
            await Task.Delay(25);
        }
    }
}
