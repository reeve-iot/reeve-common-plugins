using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Plugins.UniFi;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.UniFi.Tests;

public sealed class UniFiPluginHealthTests
{
    private static IPluginHostServices HostWith(IHttpEgress? egress)
    {
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(Substitute.For<ILogger>());
        host.TryGet<IHttpEgress>().Returns(egress);
        return host;
    }

    private static IHttpEgress EgressReturning(HttpMessageHandler handler)
    {
        var egress = Substitute.For<IHttpEgress>();
        egress.CreateHttpClient(Arg.Any<PluginHttpClientOptions?>()).Returns(_ => new HttpClient(handler));
        return egress;
    }

    private static Dictionary<string, string> Config() => new()
    {
        ["ControllerUrl"] = "https://192.168.1.1",
        ["ApiKey"] = "secret-key",
    };

    [Fact]
    public void GetHealth_unconfigured_returns_NotConfigured()
    {
        var plugin = new UniFiPlugin(Guid.NewGuid(), new Dictionary<string, string>(), HostWith(null));

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.NotConfigured);
    }

    [Fact]
    public void GetHealth_configured_before_first_scan_returns_Healthy()
    {
        var plugin = new UniFiPlugin(Guid.NewGuid(), Config(), HostWith(null));

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task GetHealth_after_unreachable_controller_returns_Degraded_with_reason()
    {
        var blocked = new HttpRequestException(
            "error",
            new Exception("Connection to '192.168.1.1' (192.168.1.1) is blocked by the SSRF egress guard."));
        var plugin = new UniFiPlugin(Guid.NewGuid(), Config(), HostWith(EgressReturning(new ThrowingHandler(blocked))));

        var result = await plugin.DiscoverAsync(CancellationToken.None);

        result.Should().BeEmpty();
        var health = plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.Degraded);
        health.Message.Should().Contain("blocked by the SSRF egress guard");
    }

    [Fact]
    public async Task GetHealth_after_successful_scan_returns_Healthy_with_count()
    {
        const string sites = """{"data":[{"id":"site-1","name":"default"}]}""";
        const string clients = """
            {"data":[
              {"macAddress":"aa:bb:cc:dd:ee:01","ipAddress":"192.168.1.10","name":"dev1"},
              {"macAddress":"aa:bb:cc:dd:ee:02"}
            ],"totalCount":2}
            """;
        var handler = new RoutingHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var body = path.EndsWith("/clients", StringComparison.Ordinal) || path.Contains("/clients", StringComparison.Ordinal)
                ? clients
                : sites;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        });
        var plugin = new UniFiPlugin(Guid.NewGuid(), Config(), HostWith(EgressReturning(handler)));

        var result = await plugin.DiscoverAsync(CancellationToken.None);

        result.Should().HaveCount(2);
        var health = plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.Healthy);
        health.Message.Should().Contain("2");
    }

    private sealed class ThrowingHandler(Exception ex) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(ex);
    }

    private sealed class RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> route) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(route(request));
    }
}
