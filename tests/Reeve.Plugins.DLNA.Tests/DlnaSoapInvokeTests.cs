using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.DLNA;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public class DlnaSoapInvokeTests
{
    private static System.Net.Http.HttpClient Client()
    {
        var host = new FakePluginHostServices();
        var egress = host.TryGet<IHttpEgress>();
        return egress?.CreateHttpClient(new PluginHttpClientOptions())
               ?? new System.Net.Http.HttpClient();
    }

    [Fact]
    public async Task GetVolume_round_trips_against_the_fake_renderer()
    {
        await using var renderer = new MockUpnpRenderer { Volume = 55 };
        var invoker = new DlnaSoapInvoker(Client());

        var resp = await invoker.InvokeAsync(
            $"http://127.0.0.1:{renderer.Port}/RenderingControl/control",
            DlnaService.RenderingControl, "GetVolume",
            default, ("InstanceID", "0"), ("Channel", "Master"));

        DlnaSoap.ReadResponseValue(resp, "CurrentVolume").Should().Be("55");
    }

    [Fact]
    public async Task Play_sends_the_correct_soapaction()
    {
        await using var renderer = new MockUpnpRenderer();
        var invoker = new DlnaSoapInvoker(Client());

        await invoker.InvokeAsync(
            $"http://127.0.0.1:{renderer.Port}/AVTransport/control",
            DlnaService.AvTransport, "Play", default, ("InstanceID", "0"), ("Speed", "1"));

        renderer.ReceivedActions.Should().Contain(a => a.Contains("AVTransport:1#Play"));
    }
}
