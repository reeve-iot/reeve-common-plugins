using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Plugins.UniFi;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Plugins.UniFi.Tests;

public sealed class UniFiPluginFetchTests
{
    private const string ControllerUrl = "https://192.168.1.1";

    private const string SitesJson =
        """{ "data": [ { "id": "site-abc", "name": "default" } ] }""";

    private const string ClientsJson =
        """
        {
          "offset": 0,
          "limit": 100,
          "count": 2,
          "totalCount": 2,
          "data": [
            {
              "id": "c1",
              "macAddress": "AA:BB:CC:11:22:33",
              "name": "esphome-fan",
              "ipAddress": "192.168.1.50",
              "type": "WIRELESS",
              "connectedAt": "2026-06-26T10:00:00Z"
            },
            {
              "id": "c2",
              "macAddress": "DD:EE:FF:44:55:66",
              "name": "nas",
              "ipAddress": "192.168.1.10",
              "type": "WIRED",
              "connectedAt": "2026-06-26T09:00:00Z"
            }
          ]
        }
        """;

    [Fact]
    public async Task DiscoverAsync_maps_clients_to_candidates()
    {
        var handler = new RoutingHandler();
        var plugin = MakePlugin(handler);

        var result = await plugin.DiscoverAsync(CancellationToken.None);

        result.Should().HaveCount(2);
        result.Should().OnlyContain(c => c.Type == "unifi");

        var fan = result.Single(c => c.Identifier == "AA:BB:CC:11:22:33");
        fan.SuggestedPluginTypeId.Should().BeNull();
        fan.Metadata["hostname"].Should().Be("esphome-fan");
        fan.Metadata["ip"].Should().Be("192.168.1.50");
        fan.Metadata["connectionType"].Should().Be("WIRELESS");
        fan.Metadata["oui"].Should().Be("AABBCC");
        fan.Metadata["mac"].Should().Be("AA:BB:CC:11:22:33");
    }

    [Fact]
    public async Task DiscoverAsync_requests_sites_and_clients_with_api_key_header()
    {
        var handler = new RoutingHandler();
        var plugin = MakePlugin(handler);

        await plugin.DiscoverAsync(CancellationToken.None);

        handler.Requests.Should().Contain(r => r.Path.EndsWith("/sites"));
        handler.Requests.Should().Contain(r => r.Path.Contains("/sites/site-abc/clients"));
        handler.Requests.Should().OnlyContain(r => r.ApiKey == "secret-key");
    }

    [Fact]
    public async Task DiscoverAsync_pages_by_actual_count_across_multiple_pages()
    {
        const string page1 =
            """
            {
              "offset": 0,
              "limit": 100,
              "count": 2,
              "totalCount": 4,
              "data": [
                { "id": "c1", "macAddress": "AA:BB:CC:11:22:33", "name": "fan" },
                { "id": "c2", "macAddress": "DD:EE:FF:44:55:66", "name": "nas" }
              ]
            }
            """;
        const string page2 =
            """
            {
              "offset": 2,
              "limit": 100,
              "count": 2,
              "totalCount": 4,
              "data": [
                { "id": "c3", "macAddress": "11:22:33:44:55:66", "name": "tv" },
                { "id": "c4", "macAddress": "77:88:99:AA:BB:CC", "name": "printer" }
              ]
            }
            """;
        var handler = new RoutingHandler
        {
            ClientsResponder = req => OffsetOf(req) >= 2 ? page2 : page1,
        };
        var plugin = MakePlugin(handler);

        var result = await plugin.DiscoverAsync(CancellationToken.None);

        result.Select(c => c.Identifier).Should().BeEquivalentTo(
            "AA:BB:CC:11:22:33", "DD:EE:FF:44:55:66", "11:22:33:44:55:66", "77:88:99:AA:BB:CC");
        handler.Requests.Should().Contain(r => r.Path.Contains("/clients") && r.Query.Contains("offset=0"));
        handler.Requests.Should().Contain(r => r.Path.Contains("/clients") && r.Query.Contains("offset=2"));
        handler.Requests.Should().NotContain(r => r.Path.Contains("/clients") && r.Query.Contains("offset=100"));
    }

    [Fact]
    public async Task DiscoverAsync_does_not_skip_clients_on_short_non_final_page()
    {
        const string page1 =
            """
            {
              "offset": 0,
              "limit": 100,
              "count": 1,
              "totalCount": 2,
              "data": [
                { "id": "c1", "macAddress": "AA:BB:CC:11:22:33", "name": "fan" }
              ]
            }
            """;
        const string page2 =
            """
            {
              "offset": 1,
              "limit": 100,
              "count": 1,
              "totalCount": 2,
              "data": [
                { "id": "c2", "macAddress": "DD:EE:FF:44:55:66", "name": "nas" }
              ]
            }
            """;
        var handler = new RoutingHandler
        {
            ClientsResponder = req => OffsetOf(req) >= 1 ? page2 : page1,
        };
        var plugin = MakePlugin(handler);

        var result = await plugin.DiscoverAsync(CancellationToken.None);

        result.Select(c => c.Identifier).Should().BeEquivalentTo(
            "AA:BB:CC:11:22:33", "DD:EE:FF:44:55:66");
        handler.Requests.Should().Contain(r => r.Path.Contains("/clients") && r.Query.Contains("offset=1"));
    }

    [Fact]
    public async Task DiscoverAsync_skips_client_without_mac_address()
    {
        const string clients =
            """
            {
              "offset": 0,
              "limit": 100,
              "count": 2,
              "totalCount": 2,
              "data": [
                { "id": "c1", "name": "macless-thing", "ipAddress": "192.168.1.99" },
                { "id": "c2", "macAddress": "AA:BB:CC:11:22:33", "name": "fan" }
              ]
            }
            """;
        var handler = new RoutingHandler { ClientsResponder = _ => clients };
        var plugin = MakePlugin(handler);

        var result = await plugin.DiscoverAsync(CancellationToken.None);

        result.Should().ContainSingle()
            .Which.Identifier.Should().Be("AA:BB:CC:11:22:33");
    }

    [Fact]
    public async Task DiscoverAsync_falls_back_to_first_site_when_named_site_missing()
    {
        const string sites = """{ "data": [ { "id": "s1", "name": "default" } ] }""";
        var handler = new RoutingHandler { SitesResponder = () => sites };
        var plugin = MakePlugin(handler, site: "guest");

        var result = await plugin.DiscoverAsync(CancellationToken.None);

        result.Should().HaveCount(2);
        handler.Requests.Should().Contain(r => r.Path.Contains("/sites/s1/clients"));
    }

    [Fact]
    public async Task DiscoverAsync_returns_empty_on_non_success_status()
    {
        var handler = new RoutingHandler { SitesStatus = HttpStatusCode.Unauthorized };
        var plugin = MakePlugin(handler);

        var result = await plugin.DiscoverAsync(CancellationToken.None);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task DiscoverAsync_pins_controller_certificate_when_configured()
    {
        const string thumbprint = "AABBCCDDEEFF00112233445566778899AABBCCDDEEFF00112233445566778899";
        var handler = new RoutingHandler();
        PluginHttpClientOptions? captured = null;
        var plugin = MakePlugin(
            handler,
            controllerUrl: "https://192.168.1.1:8443",
            pinnedCertSha256: thumbprint,
            captureOptions: o => captured = o);

        await plugin.DiscoverAsync(CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.TrustedCertificates.Should().NotBeNull();
        captured.TrustedCertificates!.Should().ContainSingle()
            .Which.Key.Should().Be("192.168.1.1");
        captured.TrustedCertificates!["192.168.1.1"].Sha256Thumbprints
            .Should().ContainSingle().Which.Should().Be(thumbprint);
    }

    [Fact]
    public async Task DiscoverAsync_does_not_pin_certificate_when_not_configured()
    {
        var handler = new RoutingHandler();
        PluginHttpClientOptions? captured = null;
        var plugin = MakePlugin(handler, captureOptions: o => captured = o);

        await plugin.DiscoverAsync(CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.TrustedCertificates.Should().BeNull();
    }

    [Fact]
    public async Task DiscoverAsync_returns_empty_for_scheme_less_controller_url()
    {
        var handler = new RoutingHandler();
        var plugin = MakePlugin(handler, controllerUrl: "192.168.1.1");

        var result = await plugin.DiscoverAsync(CancellationToken.None);

        result.Should().BeEmpty();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task DiscoverAsync_returns_empty_for_scheme_less_controller_url_even_when_pinned()
    {
        const string thumbprint = "AABBCCDDEEFF00112233445566778899AABBCCDDEEFF00112233445566778899";
        var handler = new RoutingHandler();
        var plugin = MakePlugin(handler, controllerUrl: "192.168.1.1", pinnedCertSha256: thumbprint);

        Func<Task> act = async () => await plugin.DiscoverAsync(CancellationToken.None);

        await act.Should().NotThrowAsync();
        var result = await plugin.DiscoverAsync(CancellationToken.None);
        result.Should().BeEmpty();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task DiscoverAsync_returns_partial_results_when_a_clients_page_fails()
    {
        const string page1 =
            """
            {
              "offset": 0,
              "limit": 100,
              "count": 2,
              "totalCount": 4,
              "data": [
                { "id": "c1", "macAddress": "AA:BB:CC:11:22:33", "name": "fan" },
                { "id": "c2", "macAddress": "DD:EE:FF:44:55:66", "name": "nas" }
              ]
            }
            """;
        var handler = new RoutingHandler
        {
            ClientsResponder = _ => page1,
            ClientsStatusResponder = req => OffsetOf(req) >= 2 ? HttpStatusCode.InternalServerError : null,
        };
        var plugin = MakePlugin(handler);

        var result = await plugin.DiscoverAsync(CancellationToken.None);

        result.Select(c => c.Identifier).Should().BeEquivalentTo(
            "AA:BB:CC:11:22:33", "DD:EE:FF:44:55:66");
        handler.Requests.Count(r => r.Path.Contains("/clients")).Should().Be(2);
    }

    [Fact]
    public async Task DiscoverAsync_returns_empty_when_first_clients_page_fails()
    {
        var handler = new RoutingHandler { ClientsStatus = HttpStatusCode.InternalServerError };
        var plugin = MakePlugin(handler);

        var result = await plugin.DiscoverAsync(CancellationToken.None);

        result.Should().BeEmpty();
        handler.Requests.Count(r => r.Path.Contains("/clients")).Should().Be(1);
    }

    [Fact]
    public async Task DiscoverAsync_resolves_the_named_site_not_just_the_first()
    {
        const string sites =
            """{ "data": [ { "id": "s1", "name": "default" }, { "id": "s2", "name": "guest" } ] }""";
        var handler = new RoutingHandler { SitesResponder = () => sites };
        var plugin = MakePlugin(handler, site: "guest");

        var result = await plugin.DiscoverAsync(CancellationToken.None);

        result.Should().HaveCount(2);
        handler.Requests.Should().Contain(r => r.Path.Contains("/sites/s2/clients"));
        handler.Requests.Should().NotContain(r => r.Path.Contains("/sites/s1/clients"));
    }

    [Fact]
    public async Task DiscoverAsync_stops_paging_when_cancelled()
    {
        const string page1 =
            """
            {
              "offset": 0,
              "limit": 100,
              "count": 2,
              "totalCount": 4,
              "data": [
                { "id": "c1", "macAddress": "AA:BB:CC:11:22:33", "name": "fan" },
                { "id": "c2", "macAddress": "DD:EE:FF:44:55:66", "name": "nas" }
              ]
            }
            """;
        using var cts = new CancellationTokenSource();
        var handler = new RoutingHandler
        {
            ClientsResponder = _ => page1,
            OnRequest = uri =>
            {
                if (uri.Contains("/clients") && OffsetOf(uri) >= 2) cts.Cancel();
            },
        };
        var plugin = MakePlugin(handler);

        var result = await plugin.DiscoverAsync(cts.Token);

        result.Select(c => c.Identifier).Should().BeEquivalentTo(
            "AA:BB:CC:11:22:33", "DD:EE:FF:44:55:66");
        handler.Requests.Count(r => r.Path.Contains("/clients")).Should().BeLessThanOrEqualTo(2);
    }

    [Fact]
    public async Task DiscoverAsync_returns_empty_without_requesting_clients_when_cancelled_while_resolving_the_site()
    {
        using var cts = new CancellationTokenSource();
        var handler = new RoutingHandler
        {
            OnRequest = uri =>
            {
                if (!uri.Contains("/clients")) cts.Cancel();
            },
        };
        var plugin = MakePlugin(handler);

        var result = await plugin.DiscoverAsync(cts.Token);

        result.Should().BeEmpty();
        handler.Requests.Should().NotContain(r => r.Path.Contains("/clients"));
    }

    private static int OffsetOf(string uri)
    {
        var marker = "offset=";
        var i = uri.IndexOf(marker, StringComparison.Ordinal);
        if (i < 0) return 0;
        i += marker.Length;
        var j = i;
        while (j < uri.Length && char.IsDigit(uri[j])) j++;
        return int.TryParse(uri.AsSpan(i, j - i), out var n) ? n : 0;
    }

    private static string ClientsPage(int start, int count, int? totalCount)
    {
        var clients = string.Join(",", Enumerable.Range(start, count)
            .Select(i => $$"""{ "macAddress": "02:00:{{i / 65536 % 256:X2}}:{{i / 256 % 256:X2}}:{{i % 256:X2}}:00" }"""));
        var total = totalCount is { } t ? $", \"totalCount\": {t}" : "";
        return $$"""{ "data": [ {{clients}} ]{{total}} }""";
    }

    [Fact]
    public async Task DiscoverAsync_reads_no_more_than_the_requested_page_size_from_a_page()
    {
        var handler = new RoutingHandler { ClientsResponder = uri => ClientsPage(OffsetOf(uri), 500, 150) };
        var plugin = MakePlugin(handler);

        var result = await plugin.DiscoverAsync(CancellationToken.None);

        result.Should().HaveCount(200, "each of the two pages is read only up to the 100 asked for, not the 500 sent");
        handler.Requests.Count(r => r.Path.EndsWith("/clients", StringComparison.Ordinal)).Should().Be(2);
    }

    [Fact]
    public async Task DiscoverAsync_stops_after_a_short_page_when_total_count_is_missing()
    {
        var handler = new RoutingHandler { ClientsResponder = uri => ClientsPage(OffsetOf(uri), OffsetOf(uri) == 0 ? 100 : 30, null) };
        var plugin = MakePlugin(handler);

        var result = await plugin.DiscoverAsync(CancellationToken.None);

        result.Should().HaveCount(130);
        handler.Requests.Count(r => r.Path.EndsWith("/clients", StringComparison.Ordinal)).Should().Be(2);
    }

    [Fact]
    public async Task DiscoverAsync_caps_the_number_of_clients()
    {
        var handler = new RoutingHandler { ClientsResponder = uri => ClientsPage(OffsetOf(uri), 100, null) };
        var plugin = MakePlugin(handler);

        var result = await plugin.DiscoverAsync(CancellationToken.None);

        result.Should().HaveCount(UniFiPlugin.MaxClients);
    }

    [Theory]
    [InlineData("[1, 2, 3]")]
    [InlineData("\"just a string\"")]
    [InlineData("""{ "data": [ 1, { "macAddress": 7 }, { "macAddress": "AA:BB:CC:11:22:33" } ], "totalCount": "x" }""")]
    public async Task DiscoverAsync_survives_a_malformed_clients_page(string body)
    {
        var handler = new RoutingHandler { ClientsResponder = _ => body };
        var plugin = MakePlugin(handler);

        var discover = async () => await plugin.DiscoverAsync(CancellationToken.None);

        var result = (await discover.Should().NotThrowAsync()).Subject;
        result.Select(c => c.Identifier).Should().BeSubsetOf(["AA:BB:CC:11:22:33"]);
    }

    [Theory]
    [InlineData("[1]")]
    [InlineData("""{ "data": [ 1, { "id": 5, "name": "default" }, { "id": "site-abc", "name": 3 } ] }""")]
    public async Task DiscoverAsync_survives_a_malformed_sites_page(string body)
    {
        var handler = new RoutingHandler { SitesResponder = () => body };
        var plugin = MakePlugin(handler);

        var discover = async () => await plugin.DiscoverAsync(CancellationToken.None);

        await discover.Should().NotThrowAsync();
    }

    [Fact]
    public async Task DiscoverAsync_escapes_the_site_id_in_the_clients_path()
    {
        var handler = new RoutingHandler { SitesResponder = () => """{ "data": [ { "id": "../x?y=1", "name": "default" } ] }""" };
        var plugin = MakePlugin(handler);

        await plugin.DiscoverAsync(CancellationToken.None);

        handler.Requests.Should().Contain(r => r.Path.EndsWith("/sites/..%2Fx%3Fy%3D1/clients", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiscoverAsync_does_not_buffer_an_oversized_response()
    {
        var huge = """{ "data": [ { "macAddress": "AA:BB:CC:11:22:33", "name": " """ + new string('x', (int)UniFiPlugin.MaxResponseBytes) + """ " } ] }""";
        var handler = new RoutingHandler { ClientsResponder = _ => huge };
        var plugin = MakePlugin(handler);

        var result = await plugin.DiscoverAsync(CancellationToken.None);

        result.Should().BeEmpty();
    }

    private static UniFiPlugin MakePlugin(
        RoutingHandler handler,
        string? site = "default",
        string controllerUrl = ControllerUrl,
        string? pinnedCertSha256 = null,
        Action<PluginHttpClientOptions?>? captureOptions = null)
    {
        var egress = Substitute.For<IHttpEgress>();
        egress.CreateHttpClient(Arg.Do<PluginHttpClientOptions?>(o => captureOptions?.Invoke(o)))
            .Returns(_ => new HttpClient(handler, disposeHandler: false));

        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(Substitute.For<ILogger>());
        host.TryGet<IHttpEgress>().Returns(egress);

        var config = new Dictionary<string, string>
        {
            ["ControllerUrl"] = controllerUrl,
            ["ApiKey"] = "secret-key",
        };
        if (site is not null) config["Site"] = site;
        if (pinnedCertSha256 is not null) config["PinnedCertSha256"] = pinnedCertSha256;
        return new UniFiPlugin(Guid.NewGuid(), config, host);
    }

    private sealed record CapturedRequest(string Path, string Query, string? ApiKey);

    private sealed class RoutingHandler : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = new();

        public HttpStatusCode SitesStatus { get; init; } = HttpStatusCode.OK;

        public HttpStatusCode ClientsStatus { get; init; } = HttpStatusCode.OK;

        public Func<string>? SitesResponder { get; init; }

        public Func<string, string>? ClientsResponder { get; init; }

        public Func<string, HttpStatusCode?>? ClientsStatusResponder { get; init; }

        public Action<string>? OnRequest { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            var apiKey = request.Headers.TryGetValues("X-API-KEY", out var v) ? v.FirstOrDefault() : null;
            Requests.Add(new CapturedRequest(path, uri.Query, apiKey));

            OnRequest?.Invoke(uri.ToString());
            cancellationToken.ThrowIfCancellationRequested();

            var isClients = path.Contains("/clients");
            var status = isClients
                ? (ClientsStatusResponder?.Invoke(uri.ToString()) ?? ClientsStatus)
                : SitesStatus;
            if (status != HttpStatusCode.OK)
                return Task.FromResult(new HttpResponseMessage(status));

            var body = isClients
                ? (ClientsResponder?.Invoke(uri.ToString()) ?? ClientsJson)
                : (SitesResponder?.Invoke() ?? SitesJson);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }
}
