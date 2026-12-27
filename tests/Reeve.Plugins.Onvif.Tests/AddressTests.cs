using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.Plugins.Onvif.Camera;
using Reeve.Plugins.Onvif.Simulator;
using Reeve.Plugins.Shared.Onvif;
using Xunit;

namespace Reeve.Plugins.Onvif.Tests;

public class AddressTests
{
    private static CameraAddresses Addresses(string? own, string host = "192.0.2.10", int port = 8080)
    {
        var addresses = new CameraAddresses(new OnvifEndpoint(host, port, "operator", "secret"));
        addresses.LearnOwnPort(own);
        return addresses;
    }

    [Theory]
    [InlineData("http://198.51.100.7/onvif/device_service", "http://198.51.100.7/onvif/events", "http://192.0.2.10:8080/onvif/events")]
    [InlineData("http://192.0.2.10:8080/onvif/device_service", "http://192.0.2.10:1024/event-0", "http://192.0.2.10:1024/event-0")]
    [InlineData("http://203.0.113.5:80/onvif/device_service", "http://203.0.113.5:1024/event-0?id=7", "http://192.0.2.10:1024/event-0?id=7")]
    [InlineData(null, "http://evil.example/onvif/events", "http://192.0.2.10:8080/onvif/events")]
    [InlineData(null, "/onvif/events", "http://192.0.2.10:8080/onvif/events")]
    [InlineData(null, "http://user:pass@evil.example:99/x", "http://192.0.2.10:99/x")]
    public void A_service_address_always_leads_to_the_typed_host(string? own, string advertised, string expected) =>
        Addresses(own).Service(advertised)!.AbsoluteUri.Should().Be(expected);

    [Theory]
    [InlineData("rtsp://198.51.100.7:8554/live?a=1&b=2", "rtsp://192.0.2.10:8554/live?a=1&b=2")]
    [InlineData("rtsp://admin:other@evil.example/live", "rtsp://192.0.2.10/live")]
    [InlineData("rtsps://192.0.2.10:322/live", "rtsps://192.0.2.10:322/live")]
    [InlineData("http://192.0.2.10/live", null)]
    [InlineData("not an address", null)]
    [InlineData(null, null)]
    public void A_stream_address_always_leads_to_the_typed_host_and_carries_no_account(string? advertised, string? expected) =>
        Addresses(null).Stream(advertised)?.AbsoluteUri.Should().Be(expected);

    [Fact]
    public void An_ipv6_camera_keeps_its_brackets() =>
        Addresses(null, "2001:db8::5").Stream("rtsp://[fe80::1]:554/live")!.AbsoluteUri.Should().Be("rtsp://[2001:db8::5]:554/live");

    [Fact]
    public async Task Nothing_is_sent_to_another_host_the_camera_points_at()
    {
        await using var other = await OnvifSimulator.StartAsync(new CameraModel(), host: "127.0.0.2");
        await using var rig = await Rig.StartAsync(c =>
        {
            c.AdvertisedAuthority = c.SubscriptionAuthority = "127.0.0.2:80";
            c.StreamAuthority = "evil.example:554";
            c.StreamUserInfo = "admin:other@";
        });

        await rig.UntilOnlineAsync();
        var ingest = await rig.Plugin.GetPlaneIngestAsync(Rig.Camera);
        await rig.Plugin.GetMediaOriginAsync(Rig.Camera);
        await rig.UntilCalledAsync("PullMessages", 1);

        ingest!.Address!.AbsoluteUri.Should().Be("rtsp://127.0.0.1:554/live/prof_main?tcp=1&channel=1");
        other.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task A_redirect_to_another_host_ends_in_a_refusal()
    {
        await using var other = await OnvifSimulator.StartAsync(new CameraModel { Username = null }, host: "127.0.0.2");
        using var http = new HttpClient(new RedirectingHandler(other.Address) { InnerHandler = new HttpClientHandler() });
        var soap = new OnvifSoapClient(http, new OnvifEndpoint("127.0.0.1", 80, null, null), () => DateTimeOffset.UtcNow);

        var call = () => soap.CallAsync(
            new OnvifCall(new Uri("http://127.0.0.1/onvif/device_service"), new System.Xml.Linq.XElement("GetDeviceInformation")),
            CancellationToken.None);

        (await call.Should().ThrowAsync<OnvifException>()).Which.Message.Should().Contain("another host");
    }

    private sealed class RedirectingHandler(Uri target) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = new Uri(target, request.RequestUri!.AbsolutePath);
            return base.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    public async Task The_media_plane_gets_the_stream_and_the_account_apart()
    {
        await using var rig = await Rig.StartAsync();
        await rig.UntilOnlineAsync();

        var ingest = await rig.Plugin.GetPlaneIngestAsync(Rig.Camera);

        ingest!.Kind.Should().Be(CameraPlaneIngestKind.Pull);
        ingest.Address!.UserInfo.Should().BeEmpty();
        (ingest.Username, ingest.Password).Should().Be(("operator", "c0rrect horse"));
        (await rig.Plugin.GetPlaneIngestAsync(Rig.Tamper)).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_older_media_service_gives_the_stream_too(bool media2)
    {
        await using var rig = await Rig.StartAsync(c => c.HasMedia2 = media2);
        await rig.UntilOnlineAsync();

        (await rig.Plugin.GetPlaneIngestAsync(Rig.Camera))!.Address!.AbsolutePath.Should().Be("/live/prof_main");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_still_is_offered_only_when_the_camera_gives_it_without_a_sign_in(bool needsSignIn)
    {
        await using var rig = await Rig.StartAsync(c => c.SnapshotNeedsSignIn = needsSignIn);
        await rig.UntilOnlineAsync();

        var origin = await rig.Plugin.GetMediaOriginAsync(Rig.Camera);
        await rig.Plugin.GetMediaOriginAsync(Rig.Camera);

        if (needsSignIn)
        {
            origin.Should().BeNull();
        }
        else
        {
            origin!.ResolveSnapshotUri()!.PathAndQuery.Should().Be("/snapshot.jpg?profile=prof_main");
            origin.Headers.Should().BeEmpty();
        }

        rig.Simulator.Received.Where(call => call.Operation.StartsWith("GET")).Should().ContainSingle()
            .Which.Authorization.Should().BeNull();
    }

    [Fact]
    public async Task A_camera_that_gives_no_stream_address_has_no_picture_and_no_failure()
    {
        await using var rig = await Rig.StartAsync(c => c.Misbehaviours["GetStreamUri"] = Misbehaviour.Refuse);
        await rig.UntilOnlineAsync();

        (await rig.Plugin.GetPlaneIngestAsync(Rig.Camera)).Should().BeNull();
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);
    }
}
